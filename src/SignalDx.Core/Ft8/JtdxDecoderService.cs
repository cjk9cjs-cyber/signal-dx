using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SignalDx.Audio;
using SignalDx.Geo;
using SignalDx.Models;

namespace SignalDx.Ft8;

/// <summary>
/// Runs the JTDX <c>jtdxjt9</c> decoder on a 12 kHz WAV slot and parses stdout into <see cref="DecodeHit"/>.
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
    readonly HeardCallTable _heardCalls = new();
    readonly object _procGate = new();
    Process? _running;
    CancellationTokenSource? _cts;
    int _busy;
    int _backgroundRunning;
    TaskCompletionSource<IReadOnlyList<DecodeHit>>? _backgroundDone;

    public bool IsBusy => Interlocked.CompareExchange(ref _busy, 0, 0) != 0;

    /// <summary>Drop remembered calls after a band or mode change so Hz matches stay on this band.</summary>
    public void ResetHeardCalls()
    {
        _heardCalls.Clear();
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

        // WSJT/JTDX expect …/yyMMdd_HHmmss.wav so nutc parses from the filename.
        string wavName = $"{slotUtc:yyMMdd_HHmmss}.wav";
        string wav = Wav12kWriter.WriteSlotWav(samples48k, wavName);
        string workDir = Path.GetDirectoryName(exe)!;
        string dataDir = Wav12kWriter.DecodeDirectory;
        Directory.CreateDirectory(dataDir);

        // Keep a stable copy for troubleshooting (overwrite each slot).
        try { File.Copy(wav, Path.Combine(dataDir, "last-slot.wav"), overwrite: true); }
        catch { /* ignore */ }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ct = _cts.Token;

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string arg in BuildDecodeArguments(station, ft4, depth, dataDir, wav, dxCall, dxGrid))
            psi.ArgumentList.Add(arg);

        var proc = new Process { StartInfo = psi };
        lock (_procGate) _running = proc;

        try
        {
            if (!proc.Start())
                throw new InvalidOperationException("Failed to start jtdxjt9.");

            var stdout = new StringBuilder();
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            var rxLines = new List<string>();
            bool sawRxDone = false;

            double slotSec = ft4 ? 7.5 : 15.0;
            // RX pass (ensemble) finishes in a couple of seconds. Background may run ~25 s.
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
                TryKill(proc);
                if (ct.IsCancellationRequested)
                    throw;
                throw new TimeoutException("jtdxjt9 decode timed out.");
            }

            if (!sawRxDone)
            {
                try { await proc.WaitForExitAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    TryKill(proc);
                    throw;
                }
            }

            string err = "";
            if (proc.HasExited)
            {
                try { err = await stderrTask.ConfigureAwait(false); }
                catch { /* ignore */ }
            }

            string text = string.Join('\n', rxLines);
            WriteStdout(dataDir, text, err);

            if (!string.IsNullOrEmpty(err) &&
                err.Contains("unrecognised option", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "This jtdxjt9 build does not support FT8/FT4 file flags (-8/-4). " +
                    "Use a JTDX contest (or newer) build, e.g. C:\\JTDX_contest\\bin\\jtdxjt9.exe.");
            }

            if (string.IsNullOrWhiteSpace(text) && !string.IsNullOrWhiteSpace(err))
                text = err;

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
                                TryKill(proc);
                                break;
                            }
                            if (line is null)
                                break;
                            stdout.AppendLine(line);
                            extra.Add(line);
                            if (line.Contains("<BackgroundFinished>", StringComparison.OrdinalIgnoreCase))
                                break;
                        }

                        try { await proc.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); }
                        catch { /* ignore */ }

                        string bgErr = "";
                        try { bgErr = await stderrTask.ConfigureAwait(false); }
                        catch { /* ignore */ }
                        WriteStdout(dataDir, stdout.ToString(), bgErr);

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
                        FinishProcess(proc, wav);
                        Interlocked.Exchange(ref _backgroundRunning, 0);
                        Interlocked.Exchange(ref _busy, 0);
                    }
                }, CancellationToken.None);

                return rxHits;
            }

            _backgroundDone?.TrySetResult([]);
            FinishProcess(proc, wav);
            Interlocked.Exchange(ref _busy, 0);
            return rxHits;
        }
        catch
        {
            FinishProcess(proc, wav);
            throw;
        }
    }

    /// <summary>
    /// Contest file-mode flags. Depth 3 matches the operator's JTDX Contest RX recipe
    /// (3 cycles, sensitivity 1, one ensemble member) and the TX background pass.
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

        // Depth 1 stays the short pass. Depth 2 adds cycles and the ensemble member.
        // Depth 3 follows the saved JTDX Contest settings: RX ensemble, then background.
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

    void FinishProcess(Process proc, string wav)
    {
        lock (_procGate)
        {
            if (ReferenceEquals(_running, proc))
                _running = null;
        }
        try { proc.Dispose(); } catch { /* ignore */ }
        TryDelete(wav);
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

        return ResolveHeardHashes(hits, station).OrderBy(h => h.Hz).ToList();
    }

    IReadOnlyList<DecodeHit> ResolveHeardHashes(List<DecodeHit> hits, StationSettings station)
    {
        foreach (var hit in hits)
            _heardCalls.Remember(hit);

        var resolved = RewriteHits(hits, station);
        // A restored transmitter hash can identify the partner on another decode
        // in the same slot, so run a second pass after those calls are remembered.
        return RewriteHits(resolved, station);
    }

    List<DecodeHit> RewriteHits(IReadOnlyList<DecodeHit> hits, StationSettings station)
    {
        var resolved = new List<DecodeHit>(hits.Count);
        foreach (var hit in hits)
        {
            string rewritten = _heardCalls.ResolveMessage(hit.Message, hit.Hz, hit.Utc, station.MyCall);
            var next = rewritten.Equals(hit.Message, StringComparison.Ordinal)
                ? hit
                : RebuildHit(hit, rewritten, station);
            resolved.Add(next);
            if (!ReferenceEquals(next, hit))
                _heardCalls.Remember(next);
        }
        return resolved;
    }

    DecodeHit RebuildHit(DecodeHit hit, string message, StationSettings station)
    {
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
        string my = (station.MyCall ?? "").Trim();
        string firstCall = Ft8MessageBuilder.UnwrapHashed(message.Split(' ', 2)[0]) ?? "";
        bool isToMe = !string.IsNullOrEmpty(my) &&
                      firstCall.Equals(my, StringComparison.OrdinalIgnoreCase) &&
                      !HeardCallTable.IsUnresolvedHashToken(message.Split(' ', 2)[0]);
        var (country, state) = StationLocation.FromCallAndGrid(dxCall, dxGrid);
        double? miles = Maidenhead.DistanceMiles(station.MyGrid, dxGrid);

        return new DecodeHit
        {
            Utc = hit.Utc,
            Mode = hit.Mode,
            Hz = hit.Hz,
            SnrDb = hit.SnrDb,
            Dt = hit.Dt,
            Message = message,
            DxCall = dxCall,
            DxGrid = dxGrid,
            Country = country,
            State = state,
            IsNew = !string.IsNullOrWhiteSpace(dxCall),
            IsCq = parsed.IsCq,
            IsToMe = isToMe,
            DistanceMiles = miles is double mi ? Math.Round(mi) : null
        };
    }

    DecodeHit? TryParseLine(string line, StationSettings station, DateTime slotUtc, string mode)
    {
        var m = DecodeLine.Match(line);
        if (!m.Success) return null;

        string message = StripTrailingDecodeMarks(m.Groups[5].Value);
        // Belt-and-suspenders: drop a leftover mode glyph so flags stay on the transmitter.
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
            // FT4 odd periods start on .5 s; decoder HHMMSS truncates 7.5→7, 22.5→22, …
            if (mode.Equals("FT4", StringComparison.OrdinalIgnoreCase))
                utc = SlotTiming.SnapFt4DecodeUtc(utc);
        }

        var parsed = Ft8MessageBuilder.Parse(message);
        // DxCall = transmitting / calling station (not the called party).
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
        // WSJT-X marks every decode from the current period as New. GridTracker
        // adds a Call Roster row only when that flag is set, including a station
        // heard again on a later period or after a band change.
        bool isNew = !string.IsNullOrWhiteSpace(dxCall);
        string my = (station.MyCall ?? "").Trim();
        string firstCall = Ft8MessageBuilder.UnwrapHashed(message.Split(' ', 2)[0]) ?? "";
        bool isToMe = !string.IsNullOrEmpty(my) &&
                      firstCall.Equals(my, StringComparison.OrdinalIgnoreCase);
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
        Process? p;
        lock (_procGate) p = _running;
        TryKill(p);
    }

    static void TryKill(Process? proc)
    {
        if (proc is null) return;
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // ignore
        }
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

    public void Dispose() => CancelInFlight();
}
