using System.Net;
using System.Net.Sockets;
using PhoneCam.Core.Discovery;
using PhoneCam.Core.Net;
using PhoneCam.Core.Protocol;
using PhoneCam.Core.Usb;
using PhoneCam.Core.Video;
using PhoneCam.PhoneSim;
using Xunit;

namespace PhoneCam.Tests;

public class ProtocolTests
{
    [Fact]
    public void HeaderMatchesSpecification()
    {
        // Те же байты проверяет PacketTests.testHeaderLayout в iOS-приложении.
        var packet = new Packet(PacketType.VideoFrame, 1, 0x0102030405060708, [0xAA, 0xBB]);
        Assert.Equal([0x50, 0x43, 0x41, 0x4D, 2, 1, 1, 2, 3, 4, 5, 6, 7, 8, 0, 0, 0, 2, 0xAA, 0xBB], packet.Encode());
    }

    [Fact]
    public async Task ReadsPacketsAndDetectsGarbage()
    {
        var header = new byte[ProtocolInfo.HeaderSize];
        var stream = new MemoryStream(new Packet(PacketType.Control, 0, 7, [1, 2, 3]).Encode());
        var packet = await Packet.ReadAsync(stream, header, default);
        Assert.Equal([1, 2, 3], packet!.Payload);
        Assert.Null(await Packet.ReadAsync(stream, header, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => Packet.ReadAsync(new MemoryStream(new byte[32]), header, default));
    }

    [Fact]
    public void ParsesWelcomeFromPhone()
    {
        var message = ControlMessage.Parse("""
            {"type":"welcome","protocol":1,"device":{"id":"x","name":"iPhone","model":"iPhone15,2","system":"iOS 17.5"},
             "capabilities":{"lenses":[{"id":"wide","name":"Широкий","minZoom":1,"maxZoom":10,"hasTorch":true,
             "minExposureBias":-3,"maxExposureBias":3,"formats":[{"resolution":"1080p","maxFps":60}],"stabilization":["off"]}]},
             "settings":{"lens":"front","zoom":2.5,"fps":60},"status":{"battery":0.5,"camera":"running"}}
            """u8);
        Assert.Equal("iPhone", message!.Device!.Name);
        Assert.Equal(60, message.Capabilities!.Lenses[0].Formats[0].MaxFps);
        Assert.Equal(("front", 2.5, 60), (message.ReadSettings()!.Lens, message.ReadSettings()!.Zoom, message.ReadSettings()!.Fps));
        Assert.Equal("running", message.Status!.Camera);
    }

    [Fact]
    public void SetMessageContainsOnlyChangedField() =>
        Assert.Equal("""{"type":"set","settings":{"zoom":2}}""",
            System.Text.Encoding.UTF8.GetString(ControlMessage.Set("zoom", 2).Encode()));

    [Fact]
    public void ClockUsesFastestSample()
    {
        var clock = new ClockEstimator();
        ulong now = ClockEstimator.Now;
        clock.Add(now - 100_000, now, now + 1_000_000 + 40_000); // медленный замер со сдвинутой оценкой
        clock.Add(now - 2_000, now, now - 1_000 + 1_000_000);
        Assert.Equal(2, clock.RttMs!.Value, 3);
        Assert.InRange(clock.AgeMs(now + 1_000_000 - 50_000)!.Value, 49.9, 80);
    }
}

public class DiscoveryTests
{
    [Fact]
    public void ParsesServiceAnswer()
    {
        var sender = IPAddress.Parse("192.168.1.20");
        var answer = MdnsResponder.BuildAnswer(ProtocolInfo.ServiceType, "iPhone Иван. 2", 47800,
            new Dictionary<string, string> { ["id"] = "abc", ["model"] = "iPhone15,2" });
        var device = Assert.Single(MdnsBrowser.Parse(answer, ProtocolInfo.ServiceType, sender));
        Assert.Equal(new WifiDevice("abc", "iPhone Иван. 2", "iPhone15,2", sender, 47800), device);
    }

    [Fact]
    public async Task FindsServiceOverMulticast()
    {
        using var responder = new MdnsResponder("_phonecamtest._tcp.local", "Симулятор", 1234,
            new Dictionary<string, string> { ["id"] = "sim" }, IPAddress.Loopback);
        var found = await MdnsBrowser.QueryAsync("_phonecamtest._tcp.local", TimeSpan.FromSeconds(1), default);
        Assert.Equal(new WifiDevice("sim", "Симулятор", "", IPAddress.Loopback, 1234), Assert.Single(found));
    }

    /// <summary>Роутер не передал multicast: телефон слышит только широковещательный запрос.</summary>
    [Fact]
    public async Task FindsServiceOverBroadcast()
    {
        const string service = "_phonecambroadcast._tcp.local";
        using var phone = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        int port = ((IPEndPoint)phone.Client.LocalEndPoint!).Port;
        var answer = MdnsResponder.BuildAnswer(service, "Pixel", 47800, new Dictionary<string, string> { ["id"] = "pixel" });
        var query = MdnsBrowser.QueryAsync(service, TimeSpan.FromSeconds(2), default, port);
        var request = await phone.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2));
        await phone.SendAsync(answer, request.RemoteEndPoint);
        Assert.Equal("pixel", Assert.Single(await query).Id);
    }

    /// <summary>До телефона не доходят общие запросы: остаётся прямой на известный адрес.</summary>
    [Fact]
    public async Task FindsServiceAtKnownAddress()
    {
        const string service = "_phonecamknown._tcp.local";
        using var phone = new UdpClient(new IPEndPoint(IPAddress.Parse("127.0.0.5"), 0));
        int port = ((IPEndPoint)phone.Client.LocalEndPoint!).Port;
        var answer = MdnsResponder.BuildAnswer(service, "Pixel", 47800, new Dictionary<string, string> { ["id"] = "pixel" });
        var query = MdnsBrowser.QueryAsync(service, TimeSpan.FromSeconds(2), default, port,
            [IPAddress.Parse("127.0.0.5")]);
        await phone.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2)); // широковещательный Windows доставляет и сюда
        var request = await phone.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2));
        await phone.SendAsync(answer, request.RemoteEndPoint);
        Assert.Equal(IPAddress.Parse("127.0.0.5"), Assert.Single(await query).Address);
    }

    [Theory]
    [InlineData("192.168.1.218", 24, "192.168.1.255")]
    [InlineData("172.22.64.1", 20, "172.22.79.255")]
    [InlineData("26.139.238.131", 8, "26.255.255.255")]
    public void BroadcastAddress(string address, int prefix, string expected) =>
        Assert.Equal(IPAddress.Parse(expected), MdnsBrowser.Broadcast(IPAddress.Parse(address), prefix));

    [Fact]
    public void SurvivesTruncatedAnswers()
    {
        var answer = MdnsResponder.BuildAnswer(ProtocolInfo.ServiceType, "iPhone", 47800, new Dictionary<string, string> { ["id"] = "abc" });
        for (int length = 0; length < answer.Length; length++)
            MdnsBrowser.Parse(answer.AsSpan(0, length), ProtocolInfo.ServiceType, IPAddress.Loopback);
        // Имя, ссылающееся само на себя.
        byte[] loop = [0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0xC0, 12];
        Assert.Empty(MdnsBrowser.Parse(loop, ProtocolInfo.ServiceType, IPAddress.Loopback));
    }

    [Fact]
    public void PlistRoundTrip()
    {
        var decoded = (Dictionary<string, object>)Plist.Decode(Plist.Encode(new()
        {
            ["Text"] = "a<b>&", ["Number"] = 42L, ["Flag"] = true,
            ["List"] = new List<object> { new Dictionary<string, object> { ["DeviceID"] = 3L } },
        }))!;
        Assert.Equal("a<b>&", decoded["Text"]);
        Assert.Equal(42L, decoded["Number"]);
        Assert.Equal(true, decoded["Flag"]);
        Assert.Equal(3L, ((Dictionary<string, object>)((List<object>)decoded["List"])[0])["DeviceID"]);
    }
}

public class LayoutTests
{
    [Fact]
    public void FillCropsPortraitFrame()
    {
        var layout = FrameLayout.Compute(1080, 1920, new PictureOptions());
        Assert.Equal((1080, 607.5), (layout.SrcWidth, layout.SrcHeight));
        Assert.Equal((1920, 1080), (layout.DstWidth, layout.DstHeight));
    }

    [Fact]
    public void FitKeepsWholeFrame()
    {
        var layout = FrameLayout.Compute(1080, 1920, new PictureOptions { Fit = true });
        Assert.Equal((1080, 1920), (layout.SrcWidth, layout.SrcHeight));
        Assert.Equal((608, 1080, 656), (layout.DstWidth, layout.DstHeight, layout.DstX));
    }

    [Fact]
    public void PreviewPointMapsBackToSource()
    {
        var options = new PictureOptions { Zoom = 2, FlipHorizontal = true };
        var (x, y) = FrameLayout.ToSource(0, 0.5, 1920, 1080, options)!.Value;
        Assert.Equal(0.75, x, 6);
        Assert.Equal(0.5, y, 6);
        Assert.Null(FrameLayout.ToSource(0.01, 0.5, 1080, 1920, new PictureOptions { Fit = true }));
        foreach (var o in new[] { options, new PictureOptions { Fit = true, FlipVertical = true, CropLeft = 0.1 } })
        {
            var source = FrameLayout.ToSource(0.45, 0.6, 1080, 1920, o)!.Value;
            var output = FrameLayout.ToOutput(source.X, source.Y, 1080, 1920, o);
            Assert.Equal(0.45, output.X, 6);
            Assert.Equal(0.6, output.Y, 6);
        }
    }
}

public unsafe class DecoderTests
{
    public static TheoryData<DecoderKind> Kinds => [DecoderKind.Hardware, DecoderKind.Software, DecoderKind.FFmpeg];

    [Theory, MemberData(nameof(Kinds))]
    public void DecodesEveryFrameWithoutDelay(DecoderKind kind)
    {
        IVideoDecoder decoder;
        try { decoder = DecoderFactory.Candidates(kind)[0](); }
        catch (Exception) when (kind == DecoderKind.Hardware)
        {
            return; // на сборочных серверах нет видеокарты; код ошибки зависит от драйвера
        }
        using (decoder)
        using (var encoder = new TestEncoder(1920, 1080, 30))
        {
            int received = 0;
            for (int i = 0; i < 40; i++)
            {
                var (data, keyframe) = encoder.Encode();
                decoder.Feed(keyframe ? [.. encoder.ParameterSets, .. data] : data, (ulong)i * 1000);
                while (decoder.TryReceive(out var frame))
                {
                    Assert.Equal((1920, 1080), (frame.Width, frame.Height));
                    Assert.Equal(received * 1000, frame.Timestamp);
                    AssertPattern(frame);
                    received++;
                }
                Assert.True(i + 1 - received <= 1, $"декодер удерживает {i + 1 - received} кадра");
            }
            Assert.InRange(received, 39, 40);
        }
    }

    private static void AssertPattern(in NativeFrame f)
    {
        AssertClose(TestEncoder.TopLeft, f.Y[100 * f.StrideY + 100]);
        AssertClose(TestEncoder.TopRight, f.Y[100 * f.StrideY + 1800]);
        AssertClose(TestEncoder.BottomLeft, f.Y[900 * f.StrideY + 100]);
        AssertClose(TestEncoder.BottomRight, f.Y[900 * f.StrideY + 1800]);
        AssertClose(TestEncoder.ChromaU, f.Uv[200 * f.StrideUv + 200]);
        AssertClose(TestEncoder.ChromaV, f.Uv[200 * f.StrideUv + 201]);
    }

    private static void AssertClose(int expected, int actual) => Assert.InRange(actual, expected - 3, expected + 3);
}
