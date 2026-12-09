namespace LivePhotoBox.Media.Models;

/// <summary>
/// Immutable facts describing an inspected media source file or pair.
/// </summary>
public sealed record SourceMediaFacts
{
    public required SourceProtocol Protocol { get; init; }
    public required ImageFacts PrimaryImage { get; init; }
    public VideoFacts? MotionVideo { get; init; }
    public GainMapFacts? GainMap { get; init; }
    public System.Collections.Generic.IReadOnlyList<AuxiliaryMediaFacts> AuxiliaryItems { get; init; } = [];
    public TimingFacts Timing { get; init; } = new();
    public long ProtocolTailOffset { get; init; }
    public long ProtocolTailLength { get; init; }
    public string? PairingIdentifier { get; init; }
    public string PrimarySha256 { get; init; } = string.Empty;
    public string? SecondarySha256 { get; init; }
    public System.Collections.Generic.IReadOnlyList<ConfirmedProtocolResidue> ConfirmedResidues { get; init; } = [];
    public System.Collections.Generic.IReadOnlyList<PreservationCarrier> PreservationCarriers { get; init; } = [];
}

public sealed record AuxiliaryMediaFacts
{
    public bool IsPresent { get; init; }
    public ImageContainer Container { get; init; }
    public AuxiliaryRepresentation Representation { get; init; }
    public AuxiliaryOwnership Ownership { get; init; }
    public uint ItemId { get; init; }
    public long ByteOffset { get; init; }
    public long ByteLength { get; init; }
    public string Relationship { get; init; } = string.Empty;
    public string StableIdentity { get; init; } = string.Empty;
    public string Semantic { get; init; } = string.Empty;
    public string OwnerIdentity { get; init; } = string.Empty;
    public string Sha256 { get; init; } = string.Empty;
    public AuxiliaryCodec Codec { get; init; } = AuxiliaryCodec.Unknown;
    public int SourceIndex { get; init; }
    public string ItemType { get; init; } = string.Empty;
    public bool GraphComplete { get; init; }
    public System.Collections.Generic.IReadOnlyList<HeifDependencyFacts> Dependencies { get; init; } = [];
}

public enum AuxiliaryRepresentation { Embedded, Detached, Materialized }
public enum AuxiliaryOwnership { Primary, Auxiliary }

public sealed record ImageFacts
{
    public bool IsPresent { get; init; }
    public ImageContainer Container { get; init; }
    public uint Width { get; init; }
    public uint Height { get; init; }
    public long ByteOffset { get; init; }
    public long ByteLength { get; init; }
}

public sealed record VideoFacts
{
    public bool IsPresent { get; init; }
    public VideoContainer Container { get; init; }
    public VideoCodec Codec { get; init; }
    public uint Width { get; init; }
    public uint Height { get; init; }
    public int RotationDegrees { get; init; }
    // Reflection after the clockwise rotation: 0 none, 1 horizontal, 2 vertical.
    public uint Reflection { get; init; }
    public bool HasDisplayAperture { get; init; }
    public uint CropTop { get; init; }
    public uint CropBottom { get; init; }
    public uint CropLeft { get; init; }
    public uint CropRight { get; init; }
    public double DurationSeconds { get; init; }
    public double Fps { get; init; }
    public bool HasAudio { get; init; }
    public long ByteOffset { get; init; }
    public long ByteLength { get; init; }
    public int SourceIndex { get; init; }
}

public sealed record GainMapFacts
{
    public bool IsPresent { get; init; }
    public ImageContainer Container { get; init; }
    public AuxiliaryRepresentation Representation { get; init; }
    public AuxiliaryOwnership Ownership { get; init; }
    public MediaArtifactKind OwnerArtifactRole { get; init; }
    public uint AuxiliaryIndex { get; init; } = uint.MaxValue;
    public uint ItemId { get; init; }
    public long ByteOffset { get; init; }
    public long ByteLength { get; init; }
    public string Relationship { get; init; } = string.Empty;
}

public sealed record TimingFacts
{
    public long CoverTimestampUs { get; init; }
    public long PrimaryTimestampUs { get; init; }
    public bool HasPrimaryTimestamp { get; init; }
    public int CoverFrameIndex { get; init; }
    public int TotalFrames { get; init; }
}
