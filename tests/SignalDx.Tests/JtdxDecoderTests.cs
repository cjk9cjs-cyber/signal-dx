using SignalDx.Audio;
using SignalDx.Ft8;
using SignalDx.Models;
using Xunit;

namespace SignalDx.Tests;

public class JtdxDecoderTests
{
    [Fact]
    public void Downsample48kTo12k_reduces_by_factor_of_4()
    {
        var src = new float[48000];
        for (int i = 0; i < src.Length; i++)
            src[i] = (i % 4) / 4f;

        var dst = Wav12kWriter.Downsample48kTo12k(src);
        Assert.Equal(12000, dst.Length);
    }

    [Fact]
    public void WritePcm16Mono_creates_valid_riff_header()
    {
        string path = Path.Combine(Path.GetTempPath(), $"signaldx_wav_{Guid.NewGuid():N}.wav");
        try
        {
            var samples = new float[1200];
            Wav12kWriter.WritePcm16Mono(path, samples, 12000);
            var bytes = File.ReadAllBytes(path);
            Assert.Equal((byte)'R', bytes[0]);
            Assert.Equal((byte)'I', bytes[1]);
            Assert.Equal((byte)'F', bytes[2]);
            Assert.Equal((byte)'F', bytes[3]);
            Assert.True(bytes.Length > 44);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void ParseOutput_reads_classic_jt9_lines()
    {
        var svc = new JtdxDecoderService();
        var station = new StationSettings { MyCall = "W1ABC", MyGrid = "FN42", Mode = "FT8" };
        string stdout =
            """
            153000  -12  0.2 1234 ~  CQ K1JT FN20
            153000   -8  0.1 1500 ~  W1ABC K2XYZ R-10
            153000 -24  0.3 1099 ~ 4X1TI JA3JTG -13          *
            <DecodeFinished><avexdt>  0.00<ncand>    2<rxm>  0<rxs>   0.16
            """;

        var hits = svc.ParseOutput(stdout, station, new DateTime(2026, 11, 15, 15, 30, 0, DateTimeKind.Utc), "FT8");
        Assert.Equal(3, hits.Count);
        Assert.Equal("CQ K1JT FN20", hits.First(h => h.Hz == 1234).Message);
        Assert.True(hits.First(h => h.Hz == 1234).IsCq);
        Assert.Equal("K1JT", hits.First(h => h.Hz == 1234).DxCall);
        Assert.Equal("K2XYZ", hits.First(h => h.Hz == 1500).DxCall);
        Assert.Equal("4X1TI JA3JTG -13", hits.First(h => h.Hz == 1099).Message);

        string marked =
            """
            153000 -22  0.5 1588 ~ TN8GD K8FB DM34
            153000 -20  0.5 1812 ~ ZS1MAW IT9CCB 73          |
            153000 -21  0.6  803 ~ CQ AA7VG DN45             ^
            <DecodeFinished>
            """;
        var markedHits = svc.ParseOutput(marked, station, new DateTime(2026, 11, 15, 15, 30, 0, DateTimeKind.Utc), "FT8");
        Assert.Equal(3, markedHits.Count);
        Assert.Equal("ZS1MAW IT9CCB 73", markedHits.First(h => h.Hz == 1812).Message);
        Assert.Equal("IT9CCB", markedHits.First(h => h.Hz == 1812).DxCall);
        Assert.Equal("CQ AA7VG DN45", markedHits.First(h => h.Hz == 803).Message);
        Assert.Equal("AA7VG", markedHits.First(h => h.Hz == 803).DxCall);
        Assert.All(hits, h => Assert.True(h.IsNew));

        var again = svc.ParseOutput(stdout, station, new DateTime(2026, 11, 15, 15, 30, 15, DateTimeKind.Utc), "FT8");
        Assert.All(again, h => Assert.True(h.IsNew));
    }

    [Fact]
    public void ParseOutput_Ft4PlusModeMarker_FlagsTransmitterNotCalled()
    {
        var svc = new JtdxDecoderService();
        var station = new StationSettings { MyCall = "K9CJS", MyGrid = "EN52", Mode = "FT4" };
        // FT4 uses '+' as the mode glyph. It must be stripped or DxCall becomes the called party.
        string stdout =
            """
            225330  -10  0.1 1200 +  CQ G4WJS IO91
            225330   -6  0.2 1500 +  K9CJS DL1ABC JO31
            225330  -14  0.0 1800 +  W1ABC JA1XYZ PM95
            <DecodeFinished>
            """;

        var hits = svc.ParseOutput(stdout, station, new DateTime(2026, 12, 2, 22, 53, 30, DateTimeKind.Utc), "FT4");
        Assert.Equal(3, hits.Count);

        var cq = hits.First(h => h.Hz == 1200);
        Assert.Equal("CQ G4WJS IO91", cq.Message);
        Assert.Equal("G4WJS", cq.DxCall);
        Assert.True(cq.IsCq);
        Assert.Equal("England", cq.Country);

        var toMe = hits.First(h => h.Hz == 1500);
        Assert.Equal("K9CJS DL1ABC JO31", toMe.Message);
        Assert.Equal("DL1ABC", toMe.DxCall); // transmitter, not K9CJS
        Assert.True(toMe.IsToMe);
        Assert.Equal("Germany", toMe.Country);

        var qso = hits.First(h => h.Hz == 1800);
        Assert.Equal("JA1XYZ", qso.DxCall); // transmitter, not W1ABC
        Assert.Equal("Japan", qso.Country);
    }

    [Fact]
    public void ParseOutput_Ft4_OddPeriodHhmmss_SnapsToOddSlot()
    {
        var svc = new JtdxDecoderService();
        var station = new StationSettings { MyCall = "K9CJS", MyGrid = "EN52", Mode = "FT4" };
        // JTDX prints odd FT4 starts truncated: 7.5 → 07, 22.5 → 22, 37.5 → 37.
        string stdout = "225337  -10  0.1 1200 +  CQ G4WJS IO91\n";
        var hits = svc.ParseOutput(
            stdout, station, new DateTime(2026, 12, 2, 22, 53, 37, DateTimeKind.Utc), "FT4");
        Assert.Single(hits);
        Assert.Equal(500, hits[0].Utc.Millisecond);
        Assert.False(SlotTiming.IsEvenPeriodAt(hits[0].Utc, Ft4ChannelEncoder.SlotSeconds));
    }

    [Fact]
    public void ParseOutput_reads_real_jtdx_bench_lines()
    {
        string path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SignalDx", "decode", "bench-out.txt");
        if (!File.Exists(path)) return;

        var svc = new JtdxDecoderService();
        var station = new StationSettings { MyCall = "W1ABC", MyGrid = "FN42", Mode = "FT8" };
        var hits = svc.ParseOutput(File.ReadAllText(path), station, DateTime.UtcNow, "FT8");
        Assert.True(hits.Count > 10, $"expected many decodes, got {hits.Count}");
    }

    [Fact]
    public void BuildDecodeArguments_depth3_uses_contest_ensemble_and_background()
    {
        var station = new StationSettings
        {
            MyCall = "K9CJS",
            MyGrid = "EN52",
            RxHz = 1500,
            JtdxDecodeDepth = 3
        };
        var args = JtdxDecoderService.BuildDecodeArguments(
            station, ft4: false, depth: 3, "data", "slot.wav", "DJ7M", "JN49");

        Assert.Contains("-8", args);
        Assert.Contains("-M", args);
        Assert.Equal("1", args[args.ToList().IndexOf("-M") + 1]);
        Assert.Contains("-B", args);
        Assert.Equal("K9CJS", args[args.ToList().IndexOf("-c") + 1]);
        Assert.Equal("DJ7M", args[args.ToList().IndexOf("-x") + 1]);
        Assert.Equal("slot.wav", args[^1]);
    }

    [Fact]
    public void ParseOutput_LeavesDecoderHashTextUnchanged()
    {
        var svc = new JtdxDecoderService();
        var station = new StationSettings { MyCall = "K9CJS", MyGrid = "EN52", Mode = "FT8" };

        var cq = svc.ParseOutput(
            "171900 -15  0.6 1500 ~ CQ VP2MAA FK86\n<DecodeFinished>",
            station,
            new DateTime(2027, 1, 1, 17, 19, 0, DateTimeKind.Utc),
            "FT8");
        Assert.Equal("VP2MAA", cq[0].DxCall);

        var hashed = svc.ParseOutput(
            "171915 -12  0.4 1810 ~ K9CJS <...> -12\n<DecodeFinished>",
            station,
            new DateTime(2027, 1, 1, 17, 19, 15, DateTimeKind.Utc),
            "FT8");
        Assert.Single(hashed);
        Assert.Equal("K9CJS <...> -12", hashed[0].Message);
        Assert.True(hashed[0].IsToMe);
        Assert.Null(hashed[0].DxCall);

        var resolved = svc.ParseOutput(
            "171915 -12  0.4 1810 ~ K9CJS VP2MAA -12\n171915 -12  0.4 1820 ~ K9CJS <VP2MAA> -12\n<DecodeFinished>",
            station,
            new DateTime(2027, 1, 1, 17, 19, 15, DateTimeKind.Utc),
            "FT8");
        Assert.Equal("VP2MAA", resolved.First(h => h.Hz == 1810).DxCall);
        Assert.Equal("VP2MAA", resolved.First(h => h.Hz == 1820).DxCall);
        Assert.True(resolved.First(h => h.Hz == 1820).IsToMe);
    }

    [Fact]
    public async Task DecodeSlot_KeepsNativeHashAcrossPeriodsOnADifferentHz()
    {
        string? jt9 = JtdxPaths.FindJt9();
        if (jt9 is null || Ft8CodePaths.FindFt8Code() is null)
            return;

        var station = new StationSettings
        {
            MyCall = "K9CJS",
            MyGrid = "EN52",
            Mode = "FT8",
            RxHz = 1500,
            JtdxDecodeDepth = 1,
            JtdxJt9Path = jt9
        };

        using var svc = new JtdxDecoderService();
        var t0 = new DateTime(2027, 1, 1, 19, 8, 0, DateTimeKind.Utc);
        var cq = await svc.DecodeSlotAsync(
            PadSlot(Ft8ToneGenerator.Generate("CQ VP2MAA FK86", 1500)),
            station,
            t0);
        await svc.BackgroundCompletion;
        Assert.Contains(cq, h => h.Message.Contains("CQ VP2MAA", StringComparison.Ordinal));

        var hashed = await svc.DecodeSlotAsync(
            PadSlot(Ft8ToneGenerator.Generate("K9CJS <VP2MAA> -12", 1810)),
            station,
            t0.AddSeconds(15));
        await svc.BackgroundCompletion;
        var reply = Assert.Single(hashed);
        Assert.Contains("VP2MAA", reply.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("<...>", reply.Message, StringComparison.Ordinal);
        Assert.Equal("VP2MAA", reply.DxCall);
        Assert.True(reply.IsToMe);

        var seq = new AutoSequencer();
        seq.StartWorking("VP2MAA", "FK86", "-12");
        Assert.True(seq.TryAdvanceFromDecode(reply.Message, station));
        Assert.Equal(QsoPhase.SentRogerReport, seq.Phase);

        svc.ResetHeardCalls();
        var afterBand = await svc.DecodeSlotAsync(
            PadSlot(Ft8ToneGenerator.Generate("K9CJS <VP2MAA> R-12", 1900)),
            station,
            t0.AddSeconds(30));
        await svc.BackgroundCompletion;
        var forgotten = Assert.Single(afterBand);
        Assert.Contains("<...>", forgotten.Message, StringComparison.Ordinal);
        Assert.False(seq.TryAdvanceFromDecode(forgotten.Message, station));
    }

    static float[] PadSlot(float[] audio)
    {
        var slot = new float[48000 * 15];
        Array.Copy(audio, slot, Math.Min(audio.Length, slot.Length));
        return slot;
    }

    [Fact]
    public void ParseOutput_LeavesUnresolvedHashWhenCallWasNeverHeard()
    {
        var svc = new JtdxDecoderService();
        var station = new StationSettings { MyCall = "K9CJS", MyGrid = "EN52", Mode = "FT8" };
        var hits = svc.ParseOutput(
            "171915 -12  0.4 1500 ~ K9CJS <...> FN42\n<DecodeFinished>",
            station,
            new DateTime(2027, 1, 1, 17, 19, 15, DateTimeKind.Utc),
            "FT8");
        Assert.Single(hits);
        Assert.Equal("K9CJS <...> FN42", hits[0].Message);
        Assert.True(hits[0].IsToMe);
        Assert.Null(hits[0].DxCall);
    }

    [Fact]
    public void FindJt9_locates_installed_binary_when_present()
    {
        string? path = JtdxPaths.FindJt9();
        if (path is null)
            return; // CI without JTDX
        Assert.True(File.Exists(path));
        Assert.Contains("jt9", Path.GetFileName(path), StringComparison.OrdinalIgnoreCase);
    }
}
