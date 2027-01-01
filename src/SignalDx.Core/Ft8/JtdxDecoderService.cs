using System.Diagnostics;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using SignalDx.Audio;
using SignalDx.Geo;
using SignalDx.Models;

namespace SignalDx.Ft8;

/// <summary>
/// Runs one JTDX <c>jtdxjt9</c> process for the session, the same way JTDX and WSJT-X do,
/// so the native FT8 hash table survives from one period to the next.
/// </summary>
public sealed class JtdxDecoderService : IDisposable
{
    static readonly Regex DecodeLine = new(
        // HHMMSS  SNR  DT  Hz  ~/+  message  [*]
        // Mode marker must include '+' (FT4). Omitting it left "+ CALL …" in the message,
        // so Parse treated the called station as the transmitter and painted the wrong flag.
        @"^\s*(?:(\d{6})\s+)?(-?\d+(?:\.\d+)?)\s+([+-]?\d+(?:\.\d+)?)\s+(\d+(?:\.\d+)?)\s+(?:[~+#@$&*:A-Za-z]\s+)?(.+?)\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    readonly Dictionary<string, string> _gridByCall = new(StringComparer.OrdinalIgnoreCase);
    readonly object _procGate = new();
    readonly string _sessionKey = "SignalDxJt9" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
    Process? _running;
    MemoryMappedFile? _map;
    MemoryMappedViewAccessor? _view;
    CancellationTokenSource? _cts;
    int _busy;
    int _backgroundRunning;
    int _decodeReq;
    bool _clearHashOnNextDecode;
    string? _sessionExe;
    TaskCompletionSource<IReadOnlyList<DecodeHit>>? _backgroundDone;

    public bool IsBusy => Interlocked.CompareExchange(ref _busy, 0, 0) != 0;

    /// <summary>Drop the native hash table after a band or mode change, like JTDX.</summary>
    public void ResetHeardCalls()
    {
        _clearHashOnNextDecode = true;
        _gridByCall.Clear();
    }

    /// <summary>True after the RX pass has been handed back and the Contest background pass is still running.</summary>
    public bool IsBackgroundRunning => Interlocked.CompareExchange(ref _backgroundRunning, 0, 0) != 0;

    /// <summary>Completes with decodes printed after <c>&lt;DecodeFinished&gt;</c> (background / hint marks).</summary>
    public Task<IReadOnlyList<DecodeHit>> BackgroundCompletion =>
        _backgroundDone?.Task ?? Task.FromResult<IReadOnlyList<DecodeHit>>([]);

    public bool IsAvailable(string? jt9Path) =>
        !string.IsNullOrWhiteSpace(jt9Path) && File.Exists(jt9Path);

    public string? LastStdoutPath => Path.Combine(Wav12kWriter.DecodeDirectory, "last-stdout.txt");
    public string? LastWavPath => Path.Combine(Wav12kWriter.DecodeDirectory, "last-slot.wav");

    public async Task<IReadOnlyList<DecodeHit>> DecodeSlotAsync(
        float[] samples48k,
        StationSettings station,
        DateTime slotUtc,
        CancellationToken cancellationToken = default,
        string? dxCall = null,
        string? dxGrid = null)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            throw new InvalidOperationException("Decoder busy");

        _backgroundDone = new TaskCompletionSource<IReadOnlyList<DecodeHit>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _backgroundRunning, 0);

        try
        {
            return await DecodeSlotCoreAsync(
                    samples48k, station, slotUtc, cancellationToken, dxCall, dxGrid)
                .ConfigureAwait(false);
        }
        catch
        {
            _backgroundDone.TrySetResult([]);
            Interlocked.Exchange(ref _backgroundRunning, 0);
            Interlocked.Exchange(ref _busy, 0);
            throw;
        }
    }

    async Task<IReadOnlyList<DecodeHit>> DecodeSlotCoreAsync(
        float[] samples48k,
        StationSettings station,
        DateTime slotUtc,
        CancellationToken cancellationToken,
        string? dxCall,
        string? dxGrid)
    {
        string? exe = string.IsNullOrWhiteSpace(station.JtdxJt9Path)
            ? JtdxPaths.FindJt9()
            : station.JtdxJt9Path;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            throw new FileNotFoundException("jtdxjt9.exe not found. Install JTDX or set the decoder path in Settings.");

        string mode = string.IsNullOrWhiteSpace(station.Mode) ? "FT8" : station.Mode.Trim().ToUpperInvariant();
        bool ft4 = mode.Equals("FT4", StringComparison.OrdinalIgnoreCase);
        int depth = Math.Clamp(station.JtdxDecodeDepth, 1, 3);

        string wavName = $"{slotUtc:yyMMdd_HHmmss}.wav";
        string wav = Wav12kWriter.WriteSlotWav(samples48k, wavName);
        string dataDir = Wav12kWriter.DecodeDirectory;
        Directory.CreateDirectory(dataDir);
        string sessionDir = Path.Combine(dataDir, "session");
        Directory.CreateDirectory(sessionDir);

        try { File.Copy(wav, Path.Combine(dataDir, "last-slot.wav"), overwrite: true); }
        catch { /* ignore */ }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ct = _cts.Token;

        EnsureSession(exe, sessionDir);
        Process proc = _running ?? throw new InvalidOperationException("Failed to start jtdxjt9.");

        try
        {
            short[] pcm = ToPcm16(samples48k);
            PublishDecode(pcm, station, slotUtc, ft4, depth, dxCall, dxGrid, sessionDir);

            var stdout = new StringBuilder();
            var rxLines = new List<string>();
            bool sawRxDone = false;

            double slotSec = ft4 ? 7.5 : 15.0;
            int rxTimeoutMs = (int)((slotSec + 8) * 1000);
            using var rxTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            rxTimeoutCts.CancelAfter(rxTimeoutMs);

            try
            {
                while (true)
                {
                    string? line = await proc.StandardOutput.ReadLineAsync(rxTimeoutCts.Token)
                        .ConfigureAwait(false);
                    if (line is null)
                        break;
                    stdout.AppendLine(line);
                    rxLines.Add(line);
                    if (line.Contains("<DecodeFinished>", StringComparison.OrdinalIgnoreCase))
                    {
                        sawRxDone = true;
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                StopSession();
                if (ct.IsCancellationRequested)
                    throw;
                throw new TimeoutException("jtdxjt9 decode timed out.");
            }

            // GUI recreates .lock at DecodeFinished so the next period can wait, while
            // the Contest background pass keeps going until the next decode or .bgabort.
            TouchLock(sessionDir);

            string text = string.Join('\n', rxLines);
            WriteStdout(dataDir, text, "");

            if (string.IsNullOrWhiteSpace(text) && proc.HasExited)
            {
                string err = "";
                try { err = await proc.StandardError.ReadToEndAsync(ct).ConfigureAwait(false); }
                catch { /* ignore */ }
                if (!string.IsNullOrWhiteSpace(err))
                    text = err;
            }

            var rxHits = ParseOutput(text, station, slotUtc, mode);

            if (sawRxDone && !proc.HasExited)
            {
                Interlocked.Exchange(ref _backgroundRunning, 1);
                var backgroundDone = _backgroundDone!;
                _ = Task.Run(async () =>
                {
                    var extra = new List<string>();
                    try
                    {
                        int bgTimeoutMs = 32_000;
                        using var bgCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        bgCts.CancelAfter(bgTimeoutMs);
                        while (true)
                        {
                            string? line;
                            try
                            {
                                line = await proc.StandardOutput.ReadLineAsync(bgCts.Token)
                                    .ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                AbortBackground(sessionDir);
                                break;
                            }
                            if (line is null)
                                break;
                            stdout.AppendLine(line);
                            extra.Add(line);
                            if (line.Contains("<BackgroundFinished>", StringComparison.OrdinalIgnoreCase))
                                break;
                        }

                        WriteStdout(dataDir, stdout.ToString(), "");

                        var known = new HashSet<string>(
                            rxHits.Select(HitKey), StringComparer.OrdinalIgnoreCase);
                        var fresh = ParseOutput(string.Join('\n', extra), station, slotUtc, mode)
                            .Where(h => known.Add(HitKey(h)))
                            .ToList();
                        backgroundDone.TrySetResult(fresh);
                    }
                    catch
                    {
                        backgroundDone.TrySetResult([]);
                    }
                    finally
                    {
                        TryDelete(wav);
                        Interlocked.Exchange(ref _backgroundRunning, 0);
                        Interlocked.Exchange(ref _busy, 0);
                    }
                }, CancellationToken.None);

                return rxHits;
            }

            _backgroundDone?.TrySetResult([]);
            TryDelete(wav);
            Interlocked.Exchange(ref _busy, 0);
            return rxHits;
        }
        catch
        {
            TryDelete(wav);
            throw;
        }
    }

    void EnsureSession(string exe, string sessionDir)
    {
        lock (_procGate)
        {
            if (_running is { HasExited: false } &&
                _view is not null &&
                string.Equals(_sessionExe, exe, StringComparison.OrdinalIgnoreCase))
                return;

            StopSession_NoLock();
            if (JtdxSharedBlock.ByteCount != JtdxSharedBlock.ExpectedBytes)
            {
                throw new InvalidOperationException(
                    $"JTDX shared block is {JtdxSharedBlock.ByteCount} bytes; decoder expects {JtdxSharedBlock.ExpectedBytes}.");
            }

            string native = JtdxSharedBlock.Qt5NativeKey(_sessionKey);
            _map = MemoryMappedFile.CreateOrOpen(native, JtdxSharedBlock.ExpectedBytes);
            _view = _map.CreateViewAccessor(0, JtdxSharedBlock.ExpectedBytes, MemoryMappedFileAccess.ReadWrite);
            _view.WriteArray(0, new byte[JtdxSharedBlock.ExpectedBytes], 0, JtdxSharedBlock.ExpectedBytes);

            ClearFlag(sessionDir, ".quit");
            ClearFlag(sessionDir, ".bgabort");
            TouchLock(sessionDir);

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = Path.GetDirectoryName(exe)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.Environment["OMP_STACKSIZE"] = "24M";
            foreach (string arg in BuildSessionArguments(_sessionKey, sessionDir))
                psi.ArgumentList.Add(arg);

            var proc = new Process { StartInfo = psi };
            if (!proc.Start())
                throw new InvalidOperationException("Failed to start jtdxjt9.");

            _running = proc;
            _sessionExe = exe;
            _decodeReq = 0;
        }

        // Give the decoder a moment to attach before the first unlock.
        Thread.Sleep(200);
        if (_running is null || _running.HasExited)
            throw new InvalidOperationException("jtdxjt9 exited before the shared-memory session started.");
    }

    void PublishDecode(
        short[] pcm,
        StationSettings station,
        DateTime slotUtc,
        bool ft4,
        int depth,
        string? dxCall,
        string? dxGrid,
        string sessionDir)
    {
        var view = _view ?? throw new InvalidOperationException("Decoder shared memory is not open.");
        int npts = ft4 ? JtdxSharedBlock.Ft4Samples : JtdxSharedBlock.Ft8Samples;
        int n = Math.Min(npts, pcm.Length);

        // Clear the audio window, then copy this slot. id2 is what the decoder reads
        // when dd2 is empty, scaled by 65536 the same way file mode scales a 16-bit WAV.
        var zeros = new short[npts];
        view.WriteArray(JtdxSharedBlock.Id2Offset, zeros, 0, npts);
        if (n > 0)
            view.WriteArray(JtdxSharedBlock.Id2Offset, pcm, 0, n);

        var parms = BuildParams(station, slotUtc, ft4, depth, n, dxCall, dxGrid);
        if (_clearHashOnNextDecode)
        {
            parms.LbandChanged = 1;
            parms.LmodeChanged = 1;
            _clearHashOnNextDecode = false;
        }
        parms.NdecReq = ++_decodeReq;
        byte[] raw = StructureToBytes(parms);
        view.WriteArray(JtdxSharedBlock.ParamsOffset, raw, 0, raw.Length);

        ClearFlag(sessionDir, ".bgabort");
        ClearFlag(sessionDir, ".lock");
    }

    static JtdxParams BuildParams(
        StationSettings station,
        DateTime slotUtc,
        bool ft4,
        int depth,
        int samples,
        string? dxCall,
        string? dxGrid)
    {
        depth = Math.Clamp(depth, 1, 3);
        var p = JtdxParams.CreateEmpty();
        string my = (station.MyCall ?? "").Trim();
        string his = (dxCall ?? "").Trim();
        string grid = (dxGrid ?? "").Trim();
        JtdxSharedBlock.WriteCall(p.MyCall, my);
        JtdxSharedBlock.WriteCall(p.MyBCall, my);
        JtdxSharedBlock.WriteCall(p.HisCall, his);
        JtdxSharedBlock.WriteCall(p.HisBCall, his);
        JtdxSharedBlock.WriteCall(p.HisGrid, grid.Length > 6 ? grid[..6] : grid);

        int rx = station.RxHz > 0 ? station.RxHz : 1500;
        p.NapWid = 5;
        p.Nftx = rx;
        p.Nutc = slotUtc.Hour * 10000 + slotUtc.Minute * 100 + slotUtc.Second;
        p.NtrPeriod = ft4 ? 8 : 15;
        p.Nfqso = rx;
        p.Npts8 = 74736;
        p.Nfa = 0;
        p.NfSplit = 2700;
        p.Nfb = 5000;
        p.Ntol = 20;
        p.Kin = samples;
        p.Nzhsym = ft4 ? 0 : 49;
        p.Ndepth = depth;
        p.NcandThin = 100;
        p.NtxMode = ft4 ? 4 : 8;
        p.Nmode = ft4 ? 4 : 8;
        p.Nranera = 3;
        p.Ntrials10 = 1;
        p.NtrialsRxf10 = 1;
        p.Naggressive = 1;
        p.NtopFreq65 = 2700;
        p.Nprepass = 4;
        p.NsDecAtt = 1;
        p.Nmt = 0;
        p.Nft8RxFSens = 2;
        p.Nft4Depth = depth;
        p.NrxBudget = ft4 ? 13 : 27;
        p.NbgMargin = 10;
        p.Lft4TwoPass = 1;
        p.Lft4BgTwoPass = 1;
        p.NdiskDat = 0;
        p.NewDat = 1;
        p.Nhint = 1;
        p.LcommonFt8b = 1;
        p.LmyCallStd = (byte)(my.Length > 0 ? 1 : 0);
        p.LhisCallStd = (byte)(his.Length > 0 ? 1 : 0);
        p.LenableDxSearch = 1;
        p.LwideDxSearch = 1;
        p.LbandChanged = 0;
        p.LmodeChanged = 0;

        if (depth <= 1)
        {
            p.Nft8Cycles = 3;
            p.Lft8LowTh = 1;
            p.Nft8Ensemble = 0;
        }
        else if (depth == 2)
        {
            p.Nft8Cycles = 5;
            p.Lft8LowTh = 1;
            p.Lft8SubPass = 1;
            p.Nft8Ensemble = 1;
        }
        else
        {
            p.Nft8Cycles = 3;
            p.Lft8LowTh = 1;
            p.Nft8Ensemble = 1;
            p.Nft8BgEffort = ft4 ? 0 : 1;
            p.Nft4BgEffort = ft4 ? 1 : 0;
            p.LbgSwl = 1;
            p.Nft8BgCycles = 3;
            p.Nft8BgSwlCycles = 5;
            p.LbgLowTh = 1;
            p.Nft8BgRxFSens = 2;
            p.LbgAltPass = 1;
            p.Nft8BgEnsemble = -1; // -V auto
            p.Nft8BgClassic = 6;
        }

        return p;
    }

    /// <summary>Contest shared-memory start line. The decoder stays up between periods.</summary>
    public static IReadOnlyList<string> BuildSessionArguments(string key, string sessionDir) =>
    [
        "-s", key,
        "-w", "1",
        "-m", "1",
        "-a", sessionDir,
        "-t", sessionDir
    ];

    /// <summary>
    /// Contest file-mode flags kept for tests and offline decode of a WAV list.
    /// Live slots use the shared-memory session so the hash table survives.
    /// </summary>
    public static IReadOnlyList<string> BuildDecodeArguments(
        StationSettings station,
        bool ft4,
        int depth,
        string dataDir,
        string wav,
        string? dxCall = null,
        string? dxGrid = null)
    {
        depth = Math.Clamp(depth, 1, 3);
        var args = new List<string>
        {
            ft4 ? "-4" : "-8",
            "-d", depth.ToString(CultureInfo.InvariantCulture),
            "-j", "0"
        };

        string myCall = (station.MyCall ?? "").Trim();
        string myGrid = (station.MyGrid ?? "").Trim();
        if (myCall.Length > 0)
        {
            args.Add("-c");
            args.Add(myCall);
        }
        if (myGrid.Length > 0)
        {
            args.Add("-G");
            args.Add(myGrid);
        }

        string his = (dxCall ?? "").Trim();
        string hisGrid = (dxGrid ?? "").Trim();
        if (his.Length > 0)
        {
            args.Add("-x");
            args.Add(his);
        }
        if (hisGrid.Length >= 4)
        {
            args.Add("-g");
            args.Add(hisGrid);
        }

        if (station.RxHz > 0)
        {
            args.Add("-f");
            args.Add(station.RxHz.ToString(CultureInfo.InvariantCulture));
        }

        if (depth <= 1)
        {
            args.Add("-C");
            args.Add("3");
            args.Add("-E");
            args.Add("1");
        }
        else if (depth == 2)
        {
            args.Add("-C");
            args.Add("5");
            args.Add("-E");
            args.Add("2");
            args.Add("-M");
            args.Add("1");
        }
        else
        {
            args.Add("-C");
            args.Add("3");
            args.Add("-E");
            args.Add("1");
            args.Add("-M");
            args.Add("1");
            args.Add("-B");
            args.Add("1");
            args.Add("-I");
            args.Add("1");
            args.Add("-D");
            args.Add("3");
            args.Add("-F");
            args.Add("5");
            args.Add("-Y");
            args.Add("1");
            args.Add("-Z");
            args.Add("2");
            args.Add("-U");
            args.Add("1");
            args.Add("-V");
            args.Add("auto");
            args.Add("-n");
            args.Add("6");
        }

        args.Add("-a");
        args.Add(dataDir);
        args.Add("-t");
        args.Add(dataDir);
        args.Add(wav);
        return args;
    }

    static short[] ToPcm16(ReadOnlySpan<float> samples48k)
    {
        float[] samples12k = Wav12kWriter.Downsample48kTo12k(samples48k);
        var pcm = new short[samples12k.Length];
        for (int i = 0; i < samples12k.Length; i++)
        {
            float x = Math.Clamp(samples12k[i], -1f, 1f);
            pcm[i] = (short)Math.Round(x * 32767f);
        }
        return pcm;
    }

    static byte[] StructureToBytes<T>(T value) where T : struct
    {
        int size = Marshal.SizeOf<T>();
        var bytes = new byte[size];
        IntPtr ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(value, ptr, false);
            Marshal.Copy(ptr, bytes, 0, size);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
        return bytes;
    }

    static string HitKey(DecodeHit hit) =>
        $"{hit.Hz}|{hit.Message}";

    /// <summary>Drop JTDX end marks: * hint, ^ hint, | background, + and ?.</summary>
    internal static string StripTrailingDecodeMarks(string message)
    {
        string msg = (message ?? "").Trim();
        while (msg.Length > 0)
        {
            char c = msg[^1];
            if (c is '*' or '^' or '|' or '+' or '?' or '°' || char.IsWhiteSpace(c))
                msg = msg[..^1].TrimEnd();
            else
                break;
        }
        return msg.Trim();
    }

    static void WriteStdout(string dataDir, string text, string err)
    {
        try
        {
            File.WriteAllText(
                Path.Combine(dataDir, "last-stdout.txt"),
                text + (string.IsNullOrEmpty(err) ? "" : "\n--- stderr ---\n" + err));
        }
        catch { /* ignore */ }
    }

    public IReadOnlyList<DecodeHit> ParseOutput(string stdout, StationSettings station, DateTime slotUtc, string mode)
    {
        var hits = new List<DecodeHit>();
        foreach (var raw in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith('<') || line.Contains("<DecodeFinished>", StringComparison.OrdinalIgnoreCase))
                continue;
            if (line.StartsWith("error:", StringComparison.OrdinalIgnoreCase))
                continue;
            if (line.StartsWith("--- stderr", StringComparison.OrdinalIgnoreCase))
                break;

            var hit = TryParseLine(line, station, slotUtc, mode);
            if (hit is not null)
                hits.Add(hit);
        }

        return hits.OrderBy(h => h.Hz).ToList();
    }

    DecodeHit? TryParseLine(string line, StationSettings station, DateTime slotUtc, string mode)
    {
        var m = DecodeLine.Match(line);
        if (!m.Success) return null;

        string message = StripTrailingDecodeMarks(m.Groups[5].Value);
        if (message.Length >= 2 &&
            message[0] is '~' or '+' or '#' or '@' or '$' or '&' or '*' or ':' &&
            char.IsWhiteSpace(message[1]))
            message = message[1..].Trim();
        if (string.IsNullOrWhiteSpace(message) ||
            (message.StartsWith('<') && !message.Contains(' ')))
            return null;

        if (message.Contains("pass", StringComparison.OrdinalIgnoreCase) &&
            message.Contains("thr", StringComparison.OrdinalIgnoreCase))
            return null;

        if (!double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double snr))
            return null;
        if (!double.TryParse(m.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double dt))
            return null;
        if (!double.TryParse(m.Groups[4].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double hzF))
            return null;

        DateTime utc = slotUtc;
        if (m.Groups[1].Success && m.Groups[1].Value.Length == 6 &&
            int.TryParse(m.Groups[1].Value.AsSpan(0, 2), out int hh) &&
            int.TryParse(m.Groups[1].Value.AsSpan(2, 2), out int mm) &&
            int.TryParse(m.Groups[1].Value.AsSpan(4, 2), out int ss) &&
            hh is >= 0 and <= 23 && mm is >= 0 and <= 59 && ss is >= 0 and <= 59)
        {
            utc = new DateTime(slotUtc.Year, slotUtc.Month, slotUtc.Day, hh, mm, ss, DateTimeKind.Utc);
            if (mode.Equals("FT4", StringComparison.OrdinalIgnoreCase))
                utc = SlotTiming.SnapFt4DecodeUtc(utc);
        }

        var parsed = Ft8MessageBuilder.Parse(message);
        string? dxCall = parsed.DxCall;
        string? dxGrid = parsed.DxGrid;
        if (!string.IsNullOrWhiteSpace(dxCall))
        {
            if (!string.IsNullOrWhiteSpace(dxGrid))
                _gridByCall[dxCall] = dxGrid;
            else if (_gridByCall.TryGetValue(dxCall, out string? knownGrid))
                dxGrid = knownGrid;
        }
        bool isCq = parsed.IsCq;
        bool isNew = !string.IsNullOrWhiteSpace(dxCall);
        string my = (station.MyCall ?? "").Trim();
        string firstToken = message.Split(' ', 2)[0];
        string firstCall = Ft8MessageBuilder.UnwrapHashed(firstToken) ?? "";
        bool isToMe = !string.IsNullOrEmpty(my) &&
                      firstCall.Equals(my, StringComparison.OrdinalIgnoreCase) &&
                      !Ft8MessageBuilder.IsUnresolvedHashToken(firstToken);
        var (country, state) = StationLocation.FromCallAndGrid(dxCall, dxGrid);
        double? miles = Maidenhead.DistanceMiles(station.MyGrid, dxGrid);

        return new DecodeHit
        {
            Utc = utc,
            Mode = mode,
            Hz = (int)Math.Round(hzF),
            SnrDb = Math.Round(snr, 1),
            Dt = Math.Round(dt, 2),
            Message = message,
            DxCall = dxCall,
            DxGrid = dxGrid,
            Country = country,
            State = state,
            IsNew = isNew,
            IsCq = isCq,
            IsToMe = isToMe,
            DistanceMiles = miles is double mi ? Math.Round(mi) : null
        };
    }

    public void CancelInFlight()
    {
        try { _cts?.Cancel(); } catch { /* ignore */ }
        string sessionDir = Path.Combine(Wav12kWriter.DecodeDirectory, "session");
        AbortBackground(sessionDir);
    }

    void AbortBackground(string sessionDir)
    {
        try
        {
            Directory.CreateDirectory(sessionDir);
            File.WriteAllText(Path.Combine(sessionDir, ".bgabort"), "");
        }
        catch { /* ignore */ }
    }

    void StopSession()
    {
        lock (_procGate) StopSession_NoLock();
    }

    void StopSession_NoLock()
    {
        Process? proc = _running;
        _running = null;
        _sessionExe = null;
        string sessionDir = Path.Combine(Wav12kWriter.DecodeDirectory, "session");
        try
        {
            Directory.CreateDirectory(sessionDir);
            File.WriteAllText(Path.Combine(sessionDir, ".quit"), "");
            ClearFlag(sessionDir, ".lock");
        }
        catch { /* ignore */ }

        if (proc is not null)
        {
            try
            {
                if (!proc.HasExited && !proc.WaitForExit(1500))
                    proc.Kill(entireProcessTree: true);
            }
            catch { /* ignore */ }
            try { proc.Dispose(); } catch { /* ignore */ }
        }

        try { _view?.Dispose(); } catch { /* ignore */ }
        try { _map?.Dispose(); } catch { /* ignore */ }
        _view = null;
        _map = null;
        ClearFlag(sessionDir, ".quit");
    }

    static void TouchLock(string sessionDir)
    {
        try { File.WriteAllText(Path.Combine(sessionDir, ".lock"), ""); }
        catch { /* ignore */ }
    }

    static void ClearFlag(string sessionDir, string name)
    {
        try
        {
            string path = Path.Combine(sessionDir, name);
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { /* ignore */ }
    }

    static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // leave for next cleanup
        }
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { /* ignore */ }
        StopSession();
    }
}
