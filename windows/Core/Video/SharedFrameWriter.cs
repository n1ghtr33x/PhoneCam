using System.IO.MemoryMappedFiles;
using System.Security.AccessControl;
using System.Security.Principal;

namespace PhoneCam.Core.Video;

/// <summary>Пишет кадры NV12 для виртуальной камеры. Раскладка — /protocol/PROTOCOL.md, раздел 4.</summary>
public sealed unsafe class SharedFrameWriter : IDisposable
{
    public const int MaxWidth = 1920;
    public const int MaxHeight = 1080;
    private const uint Magic = 0x4D534350;
    private const int Page = 4096;
    private const int SlotCount = 4;
    private const int SlotSize = (Page + MaxWidth * MaxHeight * 3 / 2 + Page - 1) / Page * Page;
    private const long TotalSize = Page + (long)SlotSize * SlotCount;

    private readonly object _lock = new();
    private readonly MemoryMappedFile _file;
    private readonly MemoryMappedViewAccessor _view;
    private readonly EventWaitHandle?[] _events;
    private byte* _base;

    public SharedFrameWriter() : this(DefaultPath()) { }

    public SharedFrameWriter(string path, string eventPrefix = @"Global\PhoneCam")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var stream = new FileInfo(path).Create(FileMode.OpenOrCreate, FileSystemRights.Read | FileSystemRights.Write,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.None, FileAccessRules());
        // Временный файл система держит в памяти и по возможности не сбрасывает на диск.
        File.SetAttributes(path, FileAttributes.Temporary);
        _file = MemoryMappedFile.CreateFromFile(stream, null, TotalSize, MemoryMappedFileAccess.ReadWrite,
            HandleInheritability.None, leaveOpen: false);
        _view = _file.CreateViewAccessor(0, TotalSize, MemoryMappedFileAccess.ReadWrite);
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref _base);

        Volatile.Write(ref U32(32), 0); // сначала «нет сигнала», потом остальной заголовок
        U32(4) = 1;
        U32(8) = SlotCount;
        U32(12) = SlotSize;
        // Прошлая студия могла аварийно завершиться посреди записи: снимаем нечётные счётчики.
        for (int i = 0; i < SlotCount; i++)
        {
            ref uint counter = ref U32(Page + (long)i * SlotSize);
            if ((counter & 1) != 0) counter++;
        }
        Volatile.Write(ref U32(0), Magic);
        _events = [OpenEvent($"{eventPrefix}.Frame0"), OpenEvent($"{eventPrefix}.Frame1")];
    }

    public static string DefaultPath()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "PhoneCam", $"frames-{identity.User!.Value}.bin");
    }

    /// <summary>
    /// Вызывает <paramref name="render"/> с указателем на буфер NV12 (stride == width) и публикует кадр.
    /// </summary>
    public void Write(int width, int height, Action<nint> render)
    {
        if (width is < 2 or > MaxWidth || height is < 2 or > MaxHeight || ((width | height) & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(width));
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_base == null, this);
            ulong frame = U64(16) + 1;
            long slot = Page + (long)(frame % SlotCount) * SlotSize;
            ref uint counter = ref U32(slot);
            Interlocked.Increment(ref counter); // нечётный: читатели пропускают слот
            try
            {
                U32(slot + 4) = (uint)width;
                U32(slot + 8) = (uint)height;
                U32(slot + 12) = (uint)width;
                U64(slot + 16) = frame;
                render((nint)(_base + slot + Page));
            }
            finally
            {
                Interlocked.Increment(ref counter);
            }
            Volatile.Write(ref U64(16), frame);
            Volatile.Write(ref U64(24), (ulong)Environment.TickCount64);
            Volatile.Write(ref U32(32), 1);
            _events[(frame + 1) % 2]?.Reset();
            _events[frame % 2]?.Set();
        }
    }

    /// <summary>Камера сразу переключается на заглушку.</summary>
    public void SignalLost()
    {
        lock (_lock)
            if (_base != null) Volatile.Write(ref U32(32), 0);
    }

    private ref uint U32(long offset) => ref *(uint*)(_base + offset);
    private ref ulong U64(long offset) => ref *(ulong*)(_base + offset);

    private static FileSecurity FileAccessRules()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        // Camera Frame Server работает от LocalService.
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null),
            FileSystemRights.Read, AccessControlType.Allow));
        return security;
    }

    private static EventWaitHandle? OpenEvent(string name)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new EventWaitHandleSecurity();
        security.AddAccessRule(new EventWaitHandleAccessRule(identity.User!, EventWaitHandleRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new EventWaitHandleAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            EventWaitHandleRights.Synchronize, AccessControlType.Allow));
        try
        {
            return EventWaitHandleAcl.Create(false, EventResetMode.ManualReset, name, out _, security);
        }
        catch (UnauthorizedAccessException)
        {
            return null; // событие держит другой пользователь; читатели обойдутся таймером
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_base == null) return;
            Volatile.Write(ref U32(32), 0);
            // Последние кадры не должны остаться в файле.
            for (int i = 0; i < SlotCount; i++)
                new Span<byte>(_base + Page + (long)i * SlotSize + Page, SlotSize - Page).Clear();
            _base = null;
            _view.SafeMemoryMappedViewHandle.ReleasePointer();
            _view.Dispose();
            _file.Dispose();
            foreach (var e in _events) e?.Dispose();
        }
    }
}
