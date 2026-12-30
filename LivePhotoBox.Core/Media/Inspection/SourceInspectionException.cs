using System;
using LivePhotoBox.Interop;

namespace LivePhotoBox.Media.Inspection;

public sealed class SourceInspectionException : Exception
{
    public SourceInspectionFailureCategory Category { get; }
    public SourceInspectionStage Stage { get; }
    public ulong Capability { get; }
    public string Reason { get; }
    public SourceInspectionSubcode Subcode { get; }

    public SourceInspectionException(SourceInspectionFailureCategory category,
        SourceInspectionStage stage, ulong capability, string message)
        : this(category, stage, capability, message, SourceInspectionSubcode.None)
    {
    }

    public SourceInspectionException(SourceInspectionFailureCategory category,
        SourceInspectionStage stage, ulong capability, string message, SourceInspectionSubcode subcode)
        : base(message)
    {
        Category = category;
        Stage = stage;
        Capability = capability;
        Reason = message;
        Subcode = subcode;
    }

    public SourceInspectionException(SourceInspectionFailureCategory category,
        SourceInspectionStage stage, ulong capability, string message, Exception innerException,
        SourceInspectionSubcode subcode = SourceInspectionSubcode.None)
        : base(message, innerException)
    {
        Category = category;
        Stage = stage;
        Capability = capability;
        Reason = message;
        Subcode = subcode;
    }
}

public enum SourceInspectionFailureCategory { Unsupported, Ambiguous, Malformed, InvalidArgument, Io }
public enum SourceInspectionStage { Read, Container, Metadata, Protocol, Pairing }

public enum SourceInspectionSubcode : uint
{
    None = 0,
    HeifDupMeta = 101,
    HeifDupMetaChild = 102,
    HeifDupIpco = 103,
    HeifDupIpma = 104,
    HeifDupIpmaItem = 105,
    HeifDupIpmaAssoc = 106,
    HeifMultiAuxC = 107,
    HeifDupInfeId = 108,
    HeifDupIlocId = 109,
    HeifDupIrefTarget = 110,
    HeifDupDimgSource = 111,
    HeifAuxlMultiTarget = 112,
    HeifAuxlDupItem = 113,
    HeifAuxlDupRelType = 114,
    HeifDimgCycle = 115,
    HeifDimgSharedDag = 116,
    HeifDupGainMapBind = 117,
    HwFooterVersionOrPad = 201,
    HwFooterLiveBounds = 202,
    HwVideoIsobmffRange = 203,
    HwTimingCovertimeMeta = 204,
    HwTimingTimeline = 205,
    HwTimingCoverSelect = 206,
    HwPrefixMpfVendorReject = 207,
    HwPrefixUnclassifiedGap = 208,
    HwPrefixGainMapPadNonSef = 209,
    HwPrefixGainMapOverlap = 210
}
