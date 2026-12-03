using System;
using System.IO;
using System.Threading.Tasks;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Media.Image;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using Xunit;

namespace LivePhotoBox.Core.Tests.Media;

public sealed class ImageLiveBindingGuardTests
{
    private const string MinimalGrayscaleJpegBase64 =
        "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAMCAgMCAgMDAwMEAwMEBQgFBQQEBQoHBwYIDAoMDAsKCwsNDhIQDQ4RDgsLEBYQERMUFRUVDA8XGBYUGBIUFRT/wAALCAAIAAgBAREA/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/9oACAEBAAA/AOf/AOSX/wDFpvhN/wAjr/x6694ms/8AmCdntbZx/wAvfUPIP+PflV/f5Nv/AP/Z";

    [Theory]
    [InlineData(ImageContainer.Jpeg, PreservationPolicy.BestEffort)]
    [InlineData(ImageContainer.Jpeg, PreservationPolicy.Strict)]
    [InlineData(ImageContainer.Heic, PreservationPolicy.BestEffort)]
    [InlineData(ImageContainer.Heic, PreservationPolicy.Strict)]
    [InlineData(ImageContainer.Heic, PreservationPolicy.AllowDiscard)]
    public void IsAllowed_ConversionFactsWithLiveBinding_RejectsStandaloneConversion(
        ImageContainer targetContainer,
        PreservationPolicy policy)
    {
        var facts = new ImageConversionSourceFacts
        {
            Container = ImageContainer.Jpeg,
            Codec = ImageCodec.Jpeg,
            HasLiveBinding = true
        };

        bool allowed = ImageConversionEligibility.IsAllowed(
            facts, targetContainer, policy, out string? errorMessage);

        Assert.False(allowed);
        Assert.Equal(ImageConversionEligibility.LiveBindingBlockedMessage, errorMessage);
    }

    [Theory]
    [InlineData(ImageContainer.Jpeg, PreservationPolicy.BestEffort)]
    [InlineData(ImageContainer.Heic, PreservationPolicy.BestEffort)]
    [InlineData(ImageContainer.Jpeg, PreservationPolicy.Strict)]
    public void IsAllowed_ConversionFactsWithoutLiveBindingOrSemanticAuxiliary_AllowsConversion(
        ImageContainer targetContainer,
        PreservationPolicy policy)
    {
        var facts = new ImageConversionSourceFacts
        {
            Container = ImageContainer.Jpeg,
            Codec = ImageCodec.Jpeg,
            HasLiveBinding = false
        };

        bool allowed = ImageConversionEligibility.IsAllowed(
            facts, targetContainer, policy, out string? errorMessage);

        Assert.True(allowed);
        Assert.Null(errorMessage);
    }

    [Theory]
    [InlineData(SourceProtocol.GoogleMotionPhotoV2, null, false)]
    [InlineData(SourceProtocol.OppoLivePhoto, null, false)]
    [InlineData(SourceProtocol.NonLive, "PAIR-ID-123", false)]
    [InlineData(SourceProtocol.NonLive, null, true)]
    public void IsAllowed_SourceMediaFacts_EnforcesLiveBindingGuard(
        SourceProtocol protocol,
        string? pairingIdentifier,
        bool expectedAllowed)
    {
        var sourceFacts = new SourceMediaFacts
        {
            Protocol = protocol,
            PairingIdentifier = pairingIdentifier,
            PrimaryImage = new ImageFacts
            {
                IsPresent = true,
                Container = ImageContainer.Jpeg,
                Width = 8,
                Height = 8,
                ByteLength = 512
            }
        };

        bool allowed = ImageConversionEligibility.IsAllowed(
            sourceFacts,
            ImageContainer.Jpeg,
            ImageContainer.Heic,
            PreservationPolicy.BestEffort,
            out string? errorMessage);

        Assert.Equal(expectedAllowed, allowed);
        if (expectedAllowed)
            Assert.Null(errorMessage);
        else
            Assert.Equal(ImageConversionEligibility.LiveBindingBlockedMessage, errorMessage);

        ImageConversionSourceFacts conversionFacts = ImageConversionEligibility.ToConversionFacts(sourceFacts);
        Assert.Equal(!expectedAllowed, conversionFacts.HasLiveBinding);
    }

    [Theory]
    [InlineData(ImageContainer.Jpeg, PreservationPolicy.BestEffort)]
    [InlineData(ImageContainer.Heic, PreservationPolicy.BestEffort)]
    [InlineData(ImageContainer.Heic, PreservationPolicy.Strict)]
    public async Task TryConvertAsync_LiveBindingFacts_RejectsBeforeAllocationOrFallback(
        ImageContainer targetContainer,
        PreservationPolicy policy)
    {
        using var inputWorkspace = new TestFixtureWorkspace();
        using var outputWorkspace = new MediaWorkspace();
        string source = Path.Combine(inputWorkspace.RootDirectory, "neutral-input.jpg");
        await File.WriteAllBytesAsync(source, Convert.FromBase64String(MinimalGrayscaleJpegBase64));

        ImageConversionResult result = await new ImageConverter().TryConvertAsync(new ImageConversionRequest
        {
            SourceArtifact = new MediaArtifact
            {
                Path = source,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/jpeg",
                ImageContainer = ImageContainer.Jpeg,
                ImageCodec = ImageCodec.Jpeg,
                ByteLength = new FileInfo(source).Length
            },
            TargetContainer = targetContainer,
            TargetDirectory = outputWorkspace.RootDirectory,
            PreservationPolicy = policy,
            TrustedSourceFacts = new ImageConversionSourceFacts
            {
                Container = ImageContainer.Jpeg,
                Codec = ImageCodec.Jpeg,
                HasLiveBinding = true
            }
        });

        Assert.False(result.Success);
        Assert.Null(result.OutputArtifact);
        Assert.Equal(ImageConversionEligibility.LiveBindingBlockedMessage, result.ErrorMessage);
        Assert.Equal(ConversionFailureStage.PolicyRejection, result.ExecutionRecord.Truth.FailureStage);
        Assert.Equal(ConversionFailureCategory.Unsupported, result.ExecutionRecord.Truth.FailureCategory);
        Assert.Equal(ConversionOperationKind.Unsupported, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.False(result.ExecutionRecord.Truth.FallbackOccurred);
        Assert.Empty(Directory.EnumerateFiles(outputWorkspace.RootDirectory));
    }
}
