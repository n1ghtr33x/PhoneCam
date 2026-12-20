using System.Net;
using PhoneCam.Core.Protocol;
using PhoneCam.PhoneSim;

// Имитация телефона для разработки студии без iPhone: PhoneSim [720p|1080p|4k] [30|60]
var settings = new CameraSettings
{
    Resolution = args.FirstOrDefault(a => a is "720p" or "1080p" or "4k") ?? "1080p",
    Fps = args.Contains("60") ? 60 : 30,
};
await using var phone = new PhoneSimulator(IPAddress.Any, ProtocolInfo.Port, settings);
using var responder = new MdnsResponder(ProtocolInfo.ServiceType, "Симулятор iPhone", phone.Port,
    new Dictionary<string, string> { ["v"] = "1", ["id"] = "sim", ["model"] = "iPhone0,0" });
Console.OutputEncoding = System.Text.Encoding.UTF8;
Console.WriteLine($"Симулятор слушает порт {phone.Port}. Ctrl+C — выход.");
var exit = new TaskCompletionSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    exit.TrySetResult();
};
await exit.Task;
