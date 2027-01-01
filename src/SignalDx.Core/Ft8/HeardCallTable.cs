using SignalDx.Models;

namespace SignalDx.Ft8;

/// <summary>
/// Remembers callsigns decoded in full and restores them on later hashed
/// <c>&lt;...&gt;</c> lines. The JTDX file-mode decoder is started once per slot and
/// only seeds MyCall / HisCall, so a CQ can print the full call while the next
/// QSO period hashes that same station.
/// </summary>
public sealed class HeardCallTable
{
    public const int HzTolerance = 3;
    static readonly TimeSpan TxMemory = TimeSpan.FromMinutes(12);
    static readonly TimeSpan PartnerMemory = TimeSpan.FromMinutes(20);

    readonly Dictionary<string, HeardCall> _calls = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Dictionary<string, DateTime>> _partners = new(StringComparer.OrdinalIgnoreCase);

    public void Clear()
    {
        _calls.Clear();
        _partners.Clear();
    }

    public void Remember(DecodeHit hit)
    {
        if (hit.Message is null) return;
        RememberMessage(hit.Message, hit.Hz, hit.Utc);
    }

    public void RememberMessage(string message, int hz, DateTime utc)
    {
        string clean = Ft8MessageBuilder.UnwrapHashedTokens(
            Ft8MessageBuilder.StripDecodeDecorations(message));
        var parts = clean.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return;

        var parsed = Ft8MessageBuilder.Parse(clean);
        if (!string.IsNullOrWhiteSpace(parsed.DxCall) && Ft8MessageBuilder.LooksLikeCall(parsed.DxCall))
            RememberTransmitter(parsed.DxCall, hz, utc);

        foreach (string part in parts)
        {
            string? call = Ft8MessageBuilder.UnwrapHashed(part);
            if (Ft8MessageBuilder.LooksLikeCall(call) && !IsUnresolvedHashToken(part))
                RememberCall(call!, utc);
        }

        if (parts.Length >= 2 && !parsed.IsCq)
        {
            string? called = FullCall(parts[0]);
            string? caller = FullCall(parts[1]);
            if (called is not null && caller is not null &&
                !called.Equals(caller, StringComparison.OrdinalIgnoreCase))
            {
                RememberPartner(called, caller, utc);
                RememberPartner(caller, called, utc);
            }
        }
    }

    /// <summary>
    /// Replace unresolved hash tokens when exactly one remembered call fits.
    /// Leaves <c>&lt;...&gt;</c> unchanged when the match is missing or ambiguous.
    /// </summary>
    public string ResolveMessage(string message, int hz, DateTime utc, string? myCall)
    {
        if (string.IsNullOrWhiteSpace(message) || !HasUnresolvedHash(message))
            return message;

        var parts = message.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int hashCount = parts.Count(IsUnresolvedHashToken);
        if (hashCount != 1) return message;

        string? resolved = PickCandidate(parts, hz, utc, myCall);
        if (string.IsNullOrWhiteSpace(resolved)) return message;

        for (int i = 0; i < parts.Length; i++)
        {
            if (IsUnresolvedHashToken(parts[i]))
                parts[i] = resolved;
        }
        return string.Join(' ', parts);
    }

    public static bool HasUnresolvedHash(string? message) =>
        !string.IsNullOrEmpty(message) &&
        message.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(IsUnresolvedHashToken);

    public static bool IsUnresolvedHashToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return false;
        token = token.Trim();
        if (token is "..." or "<...>" or "<.>" or "<..>") return true;
        return token.Length >= 3 && token[0] == '<' && token[^1] == '>' &&
               token[1..^1].All(c => c == '.');
    }

    string? PickCandidate(string[] parts, int hz, DateTime utc, string? myCall)
    {
        var plain = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string part in parts)
        {
            string? call = FullCall(part);
            if (call is not null) plain.Add(call);
        }

        bool cq = parts[0] is "CQ" or "QRZ" or "DE";
        int hashIndex = Array.FindIndex(parts, IsUnresolvedHashToken);
        bool hashedTransmitter = cq
            ? hashIndex is 1 or 2
            : hashIndex == 1 || (parts.Length == 1 && hashIndex == 0);

        string? picked = null;
        if (hashedTransmitter)
            picked = UniqueTransmitterOnHz(hz, utc, plain, myCall);

        if (picked is null && !hashedTransmitter && parts.Length >= 2)
        {
            string? transmitter = FullCall(parts[1]);
            if (transmitter is not null)
                picked = UniquePartner(transmitter, utc, plain, myCall);
        }

        if (picked is null) return null;
        if (!string.IsNullOrWhiteSpace(myCall) &&
            picked.Equals(myCall.Trim(), StringComparison.OrdinalIgnoreCase))
            return null;
        return picked;
    }

    string? UniqueTransmitterOnHz(int hz, DateTime utc, HashSet<string> exclude, string? myCall)
    {
        string? found = null;
        foreach (var heard in _calls.Values)
        {
            if (heard.LastTxHz is not int txHz) continue;
            if (Math.Abs(txHz - hz) > HzTolerance) continue;
            if (utc - heard.LastTxUtc > TxMemory) continue;
            if (exclude.Contains(heard.Call)) continue;
            if (!string.IsNullOrWhiteSpace(myCall) &&
                heard.Call.Equals(myCall.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;
            if (found is not null && !found.Equals(heard.Call, StringComparison.OrdinalIgnoreCase))
                return null;
            found = heard.Call;
        }
        return found;
    }

    string? UniquePartner(string transmitter, DateTime utc, HashSet<string> exclude, string? myCall)
    {
        if (!_partners.TryGetValue(transmitter, out var partners)) return null;
        string? found = null;
        foreach (var (call, seen) in partners)
        {
            if (utc - seen > PartnerMemory) continue;
            if (exclude.Contains(call)) continue;
            if (!string.IsNullOrWhiteSpace(myCall) &&
                call.Equals(myCall.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;
            if (found is not null && !found.Equals(call, StringComparison.OrdinalIgnoreCase))
                return null;
            found = call;
        }
        return found;
    }

    void RememberTransmitter(string call, int hz, DateTime utc)
    {
        var heard = RememberCall(call, utc);
        heard.LastTxHz = hz;
        heard.LastTxUtc = utc;
    }

    HeardCall RememberCall(string call, DateTime utc)
    {
        call = call.Trim().ToUpperInvariant();
        if (!_calls.TryGetValue(call, out var heard))
        {
            heard = new HeardCall { Call = call };
            _calls[call] = heard;
        }
        heard.LastHeardUtc = utc;
        return heard;
    }

    void RememberPartner(string call, string partner, DateTime utc)
    {
        if (!_partners.TryGetValue(call, out var map))
        {
            map = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            _partners[call] = map;
        }
        map[partner] = utc;
    }

    static string? FullCall(string token)
    {
        if (IsUnresolvedHashToken(token)) return null;
        string? call = Ft8MessageBuilder.UnwrapHashed(token);
        return Ft8MessageBuilder.LooksLikeCall(call) ? call!.Trim().ToUpperInvariant() : null;
    }

    sealed class HeardCall
    {
        public required string Call { get; init; }
        public DateTime LastHeardUtc { get; set; }
        public int? LastTxHz { get; set; }
        public DateTime LastTxUtc { get; set; }
    }
}
