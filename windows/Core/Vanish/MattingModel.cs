using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using PhoneCam.Core.Video;

namespace PhoneCam.Core.Vanish;

/// <summary>Маска человека 0…1. Массив переиспользуется следующим вызовом.</summary>
public readonly record struct Matte(float[] Alpha, int Width, int Height);

public interface IMatting : IDisposable
{
    string Device { get; }
    Matte Run(in NativeFrame frame);
}

public static class ModelFiles
{
    public static string Path(string name) => System.IO.Path.Combine(AppContext.BaseDirectory, "models", name);
}

/// <summary>Robust Video Matting: отделяет человека от фона и помнит предыдущие кадры.</summary>
public sealed class MattingModel : IMatting
{
    private const int LongSide = 960;
    private const float DownsampleRatio = 0.4f;
    private static readonly string[] Outputs = ["pha", "r1o", "r2o", "r3o", "r4o"];
    private static readonly string[] States = ["r1i", "r2i", "r3i", "r4i"];

    private readonly InferenceSession _session;
    private readonly RunOptions _run = new();
    private readonly OrtValue _ratio = OrtValue.CreateTensorValueFromMemory(new[] { DownsampleRatio }, [1]);
    private IDisposableReadOnlyCollection<OrtValue>? _previous;
    private OrtValue[] _initial = [];
    private float[] _input = [];
    private float[] _alpha = [];
    private (int Width, int Height) _size;

    public MattingModel(bool allowGpu)
    {
        (_session, Device) = Open(ModelFiles.Path("matting.onnx"), allowGpu);
        WarmUp();
    }

    public string Device { get; }

    private static (InferenceSession, string) Open(string path, bool allowGpu)
    {
        if (allowGpu)
        {
            try
            {
                // DirectML требует последовательного выполнения и не умеет шаблоны памяти.
                using var gpu = new SessionOptions
                {
                    EnableMemoryPattern = false,
                    ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                    LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
                };
                gpu.AppendExecutionProvider_DML(0);
                return (new InferenceSession(path, gpu), "видеокарта");
            }
            catch (Exception e) when (e is OnnxRuntimeException or EntryPointNotFoundException or DllNotFoundException)
            {
                // Нет подходящей видеокарты: медленнее, но работает.
            }
        }
        using var cpu = new SessionOptions { LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
        return (new InferenceSession(path, cpu), "процессор");
    }

    /// <summary>Первый запуск компилирует шейдеры и длится сотни миллисекунд: лучше до начала эффекта.</summary>
    public unsafe void WarmUp()
    {
        const int width = 1280, height = 720;
        var pixels = new byte[width * height * 3 / 2];
        pixels.AsSpan().Fill(128);
        fixed (byte* p = pixels)
        {
            var frame = new NativeFrame { Y = p, Uv = p + width * height, StrideY = width, StrideUv = width, Width = width, Height = height };
            Run(frame);
            Run(frame); // второй раз — уже с состоянием прошлого кадра
        }
        ResetState();
    }

    public unsafe Matte Run(in NativeFrame frame)
    {
        double scale = (double)LongSide / Math.Max(frame.Width, frame.Height);
        int width = (int)Math.Round(frame.Width * scale / 4) * 4, height = (int)Math.Round(frame.Height * scale / 4) * 4;
        if (_size != (width, height))
        {
            _size = (width, height);
            _input = new float[width * height * 3];
            _alpha = new float[width * height];
            ResetState();
        }
        float* matrix = stackalloc float[] { (float)frame.Width / width, 0, 0, 0, (float)frame.Height / height, 0 };
        fixed (float* target = _input)
            Marshal.ThrowExceptionForHR(NativeMethods.PcSampleRgb(frame, matrix, target, width, height, 1));

        using var source = OrtValue.CreateTensorValueFromMemory(_input, [1, 3, height, width]);
        var inputs = new Dictionary<string, OrtValue> { ["src"] = source, ["downsample_ratio"] = _ratio };
        for (int i = 0; i < States.Length; i++) inputs[States[i]] = _previous is null ? _initial[i] : _previous[i + 1];
        var results = _session.Run(_run, inputs, Outputs);
        _previous?.Dispose();
        _previous = results;
        results[0].GetTensorDataAsSpan<float>().CopyTo(_alpha);
        return new Matte(_alpha, width, height);
    }

    private void ResetState()
    {
        _previous?.Dispose();
        _previous = null;
        foreach (var value in _initial) value.Dispose();
        _initial = States.Select(_ => OrtValue.CreateTensorValueFromMemory(new float[1], [1, 1, 1, 1])).ToArray();
    }

    public void Dispose()
    {
        _previous?.Dispose();
        foreach (var value in _initial) value.Dispose();
        _ratio.Dispose();
        _run.Dispose();
        _session.Dispose();
    }
}
