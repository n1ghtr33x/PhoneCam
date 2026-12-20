using System.Net;
using PhoneCam.Core.Protocol;
using PhoneCam.PhoneSim;

// Имитация телефона для разработки студии без iPhone: PhoneSim [720p|1080p|4k] [30|60] [--local] [--image файл.png] [--clip ролик.mp4]
// --local — только этот компьютер (127.0.0.1), без запроса брандмауэра.
var settings = new CameraSettings
{
    Resolution = args.FirstOrDefault(a => a is "720p" or "1080p" or "4k") ?? "1080p",
    Fps = args.Contains("60") ? 60 : 30,
};
if (Array.IndexOf(args, "--image") is >= 0 and var i && i + 1 < args.Length) TestEncoder.ImagePath = args[i + 1];
var address = args.Contains("--local") ? IPAddress.Loopback : IPAddress.Any;
await using var phone = new PhoneSimulator(address, ProtocolInfo.Port, settings);
if (Array.IndexOf(args, "--clip") is >= 0 and var c && c + 1 < args.Length) phone.Clip = new Clip(args[c + 1]);
using var responder = new MdnsResponder(ProtocolInfo.ServiceType, "Симулятор iPhone", phone.Port,
    new Dictionary<string, string> { ["v"] = "1", ["id"] = "sim", ["model"] = "iPhone0,0" }, address);
Console.OutputEncoding = System.Text.Encoding.UTF8;
Console.WriteLine($"Симулятор слушает порт {phone.Port}. Ctrl+C — выход.");
var exit = new TaskCompletionSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    exit.TrySetResult();
};
await exit.Task;
