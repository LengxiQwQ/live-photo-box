using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Inspection;

public sealed class SourceInspectionSubcodeTests
{
    [Fact]
    public void Describe_WhenSubcodeIsNone_PreservesLegacyInspectStageCategoryFormat()
    {
        var ex = new SourceInspectionException(
            SourceInspectionFailureCategory.Ambiguous,
            SourceInspectionStage.Container,
            0,
            "generic container ambiguity");

        Assert.Equal(SourceInspectionSubcode.None, ex.Subcode);
        var fault = LocalInsights.Describe(ex, "Inspection");
        Assert.Equal("Inspect:Container:Ambiguous", fault.NativeCode);
        Assert.Equal("Ambiguous", fault.Code);
        Assert.Equal("Container", fault.SubStage);
    }

    [Theory]
    [InlineData(SourceInspectionStage.Container, SourceInspectionFailureCategory.Ambiguous, SourceInspectionSubcode.HeifDupIpma, "Inspect:Container:Ambiguous:HeifDupIpma")]
    [InlineData(SourceInspectionStage.Container, SourceInspectionFailureCategory.Ambiguous, SourceInspectionSubcode.HeifDimgCycle, "Inspect:Container:Ambiguous:HeifDimgCycle")]
    [InlineData(SourceInspectionStage.Container, SourceInspectionFailureCategory.Ambiguous, SourceInspectionSubcode.HeifAuxlDupRelType, "Inspect:Container:Ambiguous:HeifAuxlDupRelType")]
    [InlineData(SourceInspectionStage.Container, SourceInspectionFailureCategory.Malformed, SourceInspectionSubcode.HwPrefixMpfVendorReject, "Inspect:Container:Malformed:HwPrefixMpfVendorReject")]
    [InlineData(SourceInspectionStage.Protocol, SourceInspectionFailureCategory.Malformed, SourceInspectionSubcode.HwTimingCoverSelect, "Inspect:Protocol:Malformed:HwTimingCoverSelect")]
    [InlineData(SourceInspectionStage.Protocol, SourceInspectionFailureCategory.Malformed, SourceInspectionSubcode.HwFooterVersionOrPad, "Inspect:Protocol:Malformed:HwFooterVersionOrPad")]
    public void Describe_WhenSubcodeIsKnown_EmitsPrivacyFreeFourSegmentNativeCode(
        SourceInspectionStage stage,
        SourceInspectionFailureCategory category,
        SourceInspectionSubcode subcode,
        string expectedNativeCode)
    {
        var ex = new SourceInspectionException(category, stage, 0, "C:\\Users\\PrivateUser\\secret.heic failed", subcode);
        var fault = LocalInsights.Describe(ex, "Split");

        Assert.Equal(expectedNativeCode, fault.NativeCode);
        Assert.DoesNotContain("PrivateUser", fault.NativeCode);
        Assert.DoesNotContain("secret", fault.NativeCode);
    }

    [Fact]
    public void Describe_WhenSubcodeIsUnknownNonZero_EmitsNumericCodeWithoutRawMessage()
    {
        var unknownSubcode = (SourceInspectionSubcode)999u;
        var ex = new SourceInspectionException(
            SourceInspectionFailureCategory.Malformed,
            SourceInspectionStage.Protocol,
            0,
            "raw diagnostic text must never leak",
            unknownSubcode);

        var fault = LocalInsights.Describe(ex, "Convert");
        Assert.Equal("Inspect:Protocol:Malformed:Code999", fault.NativeCode);
    }

    [Fact]
    public void SourceInspectionFailure_ToException_PropagatesSubcode()
    {
        var failure = new SourceInspectionFailure(
            SourceInspectionFailureCategory.Malformed,
            SourceInspectionStage.Container,
            0,
            "corrupted secondary",
            SourceInspectionSubcode.HwPrefixMpfVendorReject);

        SourceInspectionException ex = failure.ToException();
        Assert.Equal(SourceInspectionSubcode.HwPrefixMpfVendorReject, ex.Subcode);
        Assert.Equal("Inspect:Container:Malformed:HwPrefixMpfVendorReject",
            LocalInsights.Describe(ex, "Split").NativeCode);
    }
}
