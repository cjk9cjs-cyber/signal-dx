using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SignalDx.Ft8;

/// <summary>
/// JTDX Contest <c>dec_data</c> shared with <c>jtdxjt9 -s</c>.
/// Layout matches <c>commons.h</c> / <c>lib/jt9com.f90</c> for iface of the installed rc13 decoder.
/// </summary>
internal static class JtdxSharedBlock
{
    public const int NsMax = 6827;
    public const int NtMax = 120;
    public const int SampleRate = 12000;
    public const int NMax = NtMax * SampleRate;
    public const int Ft8Samples = 180000;
    public const int Ft4Samples = 73728;
    public const int ExpectedBytes = 13_692_348;

    public static int ByteCount => Marshal.SizeOf<DecData>();

    public static int ParamsOffset => Marshal.OffsetOf<DecData>(nameof(DecData.Params)).ToInt32();

    public static int Id2Offset => Marshal.OffsetOf<DecData>(nameof(DecData.Id2)).ToInt32();

    /// <summary>Qt 5 Windows native key for <c>QSharedMemory::setKey</c>.</summary>
    public static string Qt5NativeKey(string key)
    {
        var letters = new StringBuilder(key.Length);
        foreach (char c in key)
        {
            if (c is >= 'A' and <= 'Z' or >= 'a' and <= 'z')
                letters.Append(c);
        }

        byte[] hash = SHA1.HashData(Encoding.UTF8.GetBytes(key));
        var hex = Convert.ToHexString(hash).ToLowerInvariant();
        return "qipc_sharedmemory_" + letters + hex;
    }

    public static void WriteCall(byte[] dest, string? call)
    {
        Array.Clear(dest);
        string text = (call ?? "").Trim();
        if (text.Length == 0) return;
        if (text.Length > 11) text = text[..11];
        Encoding.ASCII.GetBytes(text, dest);
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct JtdxParams
{
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 12)] public byte[] MyCall;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 12)] public byte[] MyBCall;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 12)] public byte[] HisCall;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 12)] public byte[] HisBCall;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)] public byte[] HisGrid;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 10)] public int[] ListUtc;
    public int NapWid;
    public int NQsoProgress;
    public int Nftx;
    public int Nutc;
    public int NtrPeriod;
    public int Nfqso;
    public int Npts8;
    public int Nfa;
    public int NfSplit;
    public int Nfb;
    public int Ntol;
    public int Kin;
    public int Nzhsym;
    public int Ndepth;
    public int NcandThin;
    public int NdtCenter;
    public int Nft8Cycles;
    public int Nft8SwlCycles;
    public int NtxMode;
    public int Nmode;
    public int Nlist;
    public int Nranera;
    public int Ntrials10;
    public int NtrialsRxf10;
    public int Naggressive;
    public int NharmonicsDepth;
    public int NtopFreq65;
    public int Nprepass;
    public int NsDecAtt;
    public int NlastTx;
    public int Ndelay;
    public int Nmt;
    public int Nft8RxFSens;
    public int Nft4Depth;
    public int NsecBandChanged;
    public int Nft8Ensemble;
    public int Nft8BgEffort;
    public int NbgMargin;
    public int NbgBudget;
    public int NrxBudget;
    public int Nft8BgCycles;
    public int Nft8BgSwlCycles;
    public int Nft8BgEnsemble;
    public int Nft8BgRxFSens;
    public byte NdiskDat;
    public byte NewDat;
    public byte Nagain;
    public byte NagainFil;
    public byte Nswl;
    public byte Nfilter;
    public byte NstopHint;
    public byte Nagcc;
    public byte Nhint;
    public byte FmaskAct;
    public byte ShowHarmonics;
    public byte Lft8LowTh;
    public byte Lft8SubPass;
    public byte Ltxing;
    public byte LhideTest;
    public byte LhideTelemetry;
    public byte LhideFt8Dupes;
    public byte Lhound;
    public byte LhideHash;
    public byte LcommonFt8b;
    public byte LmyCallStd;
    public byte LhisCallStd;
    public byte LapMyc;
    public byte LmodeChanged;
    public byte LbandChanged;
    public byte LenableDxSearch;
    public byte LwideDxSearch;
    public byte LmultInst;
    public byte LskipTx1;
    public byte LforceSync;
    public byte LearlyStart;
    public byte Lft8DeepOsd;
    public byte Lft8TwoPass;
    public byte Lft8AltPass;
    public byte LbgSwl;
    public byte LbgDeepOsd;
    public byte LbgTwoPass;
    public byte LbgAltPass;
    public byte LbgLowTh;
    public byte LbgSubPass;
    public int Nft8BgClassic;
    public byte Lft4AltPass;
    public byte Lft4TwoPass;
    public int Nft4Ensemble;
    public byte Lft4DeepOsd;
    public int Nft4BgEnsemble;
    public int Nft4BgDepth;
    public byte Lft4BgDeepOsd;
    public byte Lft4BgAltPass;
    public byte Lft4BgTwoPass;
    public byte Lft4BgResidual;
    public int Nft4Sens;
    public int Nft4BgSens;
    public int Nft4RxFSens;
    public int Nft4BgRxFSens;
    public int NdecReq;
    public int Nft4BgEffort;
    public int NsFtol;

    public static JtdxParams CreateEmpty() => new()
    {
        MyCall = new byte[12],
        MyBCall = new byte[12],
        HisCall = new byte[12],
        HisBCall = new byte[12],
        HisGrid = new byte[6],
        ListUtc = new int[10]
    };
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct DecData
{
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 184 * JtdxSharedBlock.NsMax)]
    public float[] Ss;

    [MarshalAs(UnmanagedType.ByValArray, SizeConst = JtdxSharedBlock.NsMax)]
    public float[] Savg;

    [MarshalAs(UnmanagedType.ByValArray, SizeConst = JtdxSharedBlock.NMax)]
    public short[] Id2;

    [MarshalAs(UnmanagedType.ByValArray, SizeConst = JtdxSharedBlock.NMax)]
    public float[] Dd2;

    public JtdxParams Params;
}
