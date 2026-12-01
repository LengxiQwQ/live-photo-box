using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Media;
using LivePhotoBox.Media.Image;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Video;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Models;

namespace LivePhotoBox.Services;

/// <summary>
/// Session-scoped single-flight cache for neutral bundle preparation and
/// underlying image/video conversions within an explicit batch operation
/// (for example CLI <c>--all-variants</c>).
/// </summary>
internal sealed class NeutralPreparationSessionCache : IDisposable
{
    internal sealed record CreationAttempt(NeutralPreparationSessionCache? Cache, Exception? Failure);

    private readonly MediaWorkspace _workspace;
    private readonly ConcurrentDictionary<BundleKey, Lazy<Task<NeutralPreparationAttempt>>> _bundleCache = new();
    private readonly ConcurrentDictionary<ImageConversionKey, Lazy<Task<ImageConversionResult>>> _imageCache = new();
    private readonly ConcurrentDictionary<VideoConversionKey, Lazy<Task<VideoConversionResult>>> _videoCache = new();

    private long _bundleHits;
    private long _bundleMisses;
    private long _imageHits;
    private long _imageMisses;
    private long _videoHits;
    private long _videoMisses;
    private int _disposed;

    private NeutralPreparationSessionCache(MediaWorkspace workspace) => _workspace = workspace;

    internal string WorkspaceRootDirectory => _workspace.RootDirectory;
    internal long BundleHits => Volatile.Read(ref _bundleHits);
    internal long BundleMisses => Volatile.Read(ref _bundleMisses);
    internal long ImageHits => Volatile.Read(ref _imageHits);
    internal long ImageMisses => Volatile.Read(ref _imageMisses);
    internal long VideoHits => Volatile.Read(ref _videoHits);
    internal long VideoMisses => Volatile.Read(ref _videoMisses);

    internal static CreationAttempt TryCreate(CancellationToken token = default)
    {
        var workspaceAttempt = MediaWorkspace.TryCreate(token);
        if (workspaceAttempt.Failure is { } failure)
            return new(null, failure);
        return new(new NeutralPreparationSessionCache(workspaceAttempt.Workspace!), null);
    }

    internal Task<NeutralPreparationAttempt> GetOrPrepareAsync(
        string primaryPath,
        string? secondaryPath,
        MediaFormatRequirement requirement,
        PreservationPolicy preservationPolicy,
        SelectionIntent selectionIntent,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(primaryPath);
        ArgumentNullException.ThrowIfNull(requirement);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (token.IsCancellationRequested)
        {
            return Task.FromResult(new NeutralPreparationAttempt(
                null,
                new OperationCanceledException(token),
                ProductOperationStage.Inspection));
        }

        string normalizedPrimary = Path.GetFullPath(primaryPath);
        string? normalizedSecondary = string.IsNullOrEmpty(secondaryPath) ? null : Path.GetFullPath(secondaryPath);
        var key = new BundleKey(normalizedPrimary, normalizedSecondary, selectionIntent, preservationPolicy, requirement);

        var created = new Lazy<Task<NeutralPreparationAttempt>>(
            () =>
            {
                var service = new NeutralMediaService(this);
                return selectionIntent == SelectionIntent.UserComposition && !string.IsNullOrEmpty(normalizedSecondary)
                    ? service.TryCreateCompositionBundleAsync(
                        normalizedPrimary, normalizedSecondary, _workspace, requirement, preservationPolicy, token)
                    : service.TryCreateNeutralBundleAsync(
                        normalizedPrimary, normalizedSecondary, _workspace, requirement, preservationPolicy, token);
            },
            LazyThreadSafetyMode.ExecutionAndPublication);

        var existing = _bundleCache.GetOrAdd(key, created);
        if (ReferenceEquals(existing, created))
            Interlocked.Increment(ref _bundleMisses);
        else
            Interlocked.Increment(ref _bundleHits);

        return AwaitWithEvictionAsync(_bundleCache, key, existing, static attempt => attempt.Succeeded);
    }

    internal Task<ImageConversionResult> ConvertImageAsync(
        ImageConverter converter,
        ImageConversionRequest request,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(converter);
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (token.IsCancellationRequested || request.SourceArtifact.Sha256 is not { Length: 64 } sha256)
            return converter.TryConvertAsync(request, token);

        var key = new ImageConversionKey(
            sha256.ToUpperInvariant(),
            request.SourceArtifact.ImageContainer,
            request.TargetContainer,
            request.Quality,
            request.PreservationPolicy,
            request.TrustedSourceFacts,
            GainMapBindingKey.FromBinding(request.TrustedHdrGainMapBinding),
            request.TargetHdrGainMapSemantic,
            request.HdrOutputPolicy,
            request.Transform);

        var created = new Lazy<Task<ImageConversionResult>>(
            () => converter.TryConvertAsync(request with { TargetDirectory = _workspace.RootDirectory }, token),
            LazyThreadSafetyMode.ExecutionAndPublication);

        var existing = _imageCache.GetOrAdd(key, created);
        if (ReferenceEquals(existing, created))
            Interlocked.Increment(ref _imageMisses);
        else
            Interlocked.Increment(ref _imageHits);

        return AwaitWithEvictionAsync(
            _imageCache,
            key,
            existing,
            static result => result.Success && result.OutputArtifact is not null);
    }

    internal Task<VideoConversionResult> ConvertVideoAsync(
        VideoConverter converter,
        VideoConversionRequest request,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(converter);
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (token.IsCancellationRequested || request.SourceArtifact.Sha256 is not { Length: 64 } sha256)
            return converter.TryConvertAsync(request, token);

        var key = new VideoConversionKey(
            sha256.ToUpperInvariant(),
            request.SourceArtifact.VideoContainer,
            request.SourceArtifact.VideoCodec,
            request.TargetContainer,
            request.TargetCodec,
            request.Crf,
            request.KeepVideoStabilizationEdges,
            request.TargetFps,
            request.RequireAllIntra,
            request.PreferHardwareAcceleration,
            request.PreservationPolicy,
            request.TrustedSourceFacts);

        var created = new Lazy<Task<VideoConversionResult>>(
            () => converter.TryConvertAsync(request with { TargetDirectory = _workspace.RootDirectory }, token),
            LazyThreadSafetyMode.ExecutionAndPublication);

        var existing = _videoCache.GetOrAdd(key, created);
        if (ReferenceEquals(existing, created))
            Interlocked.Increment(ref _videoMisses);
        else
            Interlocked.Increment(ref _videoHits);

        return AwaitWithEvictionAsync(
            _videoCache,
            key,
            existing,
            static result => result.Success && result.OutputArtifact is not null);
    }

    private static async Task<TResult> AwaitWithEvictionAsync<TKey, TResult>(
        ConcurrentDictionary<TKey, Lazy<Task<TResult>>> cache,
        TKey key,
        Lazy<Task<TResult>> entry,
        Func<TResult, bool> isSuccess)
        where TKey : notnull
    {
        try
        {
            TResult result = await entry.Value.ConfigureAwait(false);
            if (!isSuccess(result))
                cache.TryRemove(KeyValuePair.Create(key, entry));
            return result;
        }
        catch
        {
            cache.TryRemove(KeyValuePair.Create(key, entry));
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _bundleCache.Clear();
        _imageCache.Clear();
        _videoCache.Clear();
        _workspace.Dispose();
    }

    private sealed class BundleKey : IEquatable<BundleKey>
    {
        public string PrimaryPath { get; }
        public string? SecondaryPath { get; }
        public SelectionIntent SelectionIntent { get; }
        public PreservationPolicy PreservationPolicy { get; }
        public MediaFormatRequirement Requirement { get; }

        public BundleKey(
            string primaryPath,
            string? secondaryPath,
            SelectionIntent selectionIntent,
            PreservationPolicy preservationPolicy,
            MediaFormatRequirement requirement)
        {
            PrimaryPath = primaryPath;
            SecondaryPath = secondaryPath;
            SelectionIntent = selectionIntent;
            PreservationPolicy = preservationPolicy;
            Requirement = requirement;
        }

        public bool Equals(BundleKey? other)
        {
            if (other is null) return false;
            if (ReferenceEquals(this, other)) return true;
            return string.Equals(PrimaryPath, other.PrimaryPath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(SecondaryPath, other.SecondaryPath, StringComparison.OrdinalIgnoreCase)
                && SelectionIntent == other.SelectionIntent
                && PreservationPolicy == other.PreservationPolicy
                && Requirement.Equals(other.Requirement);
        }

        public override bool Equals(object? obj) => obj is BundleKey other && Equals(other);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(PrimaryPath, StringComparer.OrdinalIgnoreCase);
            hash.Add(SecondaryPath, StringComparer.OrdinalIgnoreCase);
            hash.Add(SelectionIntent);
            hash.Add(PreservationPolicy);
            hash.Add(Requirement);
            return hash.ToHashCode();
        }
    }

    private sealed record GainMapBindingKey(
        string SourceSha256,
        string PrimaryImageSha256,
        ImageContainer SourceContainer,
        string StableIdentity,
        string InspectedStableIdentity,
        string Semantic,
        string OwnerIdentity,
        string InspectedOwnerIdentity,
        string Relationship,
        string GainMapSha256,
        uint ItemId,
        uint AuxiliaryIndex,
        long ByteOffset,
        long ByteLength,
        long SourceByteOffset,
        long SourceByteLength,
        AuxiliaryRepresentation Representation,
        AuxiliaryOwnership Ownership,
        MediaArtifactKind OwnerArtifactRole)
    {
        public static GainMapBindingKey? FromBinding(ImageHdrGainMapSourceBinding? binding) =>
            binding is null
                ? null
                : new GainMapBindingKey(
                    binding.SourceSha256,
                    binding.PrimaryImageSha256,
                    binding.SourceContainer,
                    binding.StableIdentity,
                    binding.InspectedStableIdentity,
                    binding.Semantic,
                    binding.OwnerIdentity,
                    binding.InspectedOwnerIdentity,
                    binding.Relationship,
                    binding.GainMapSha256,
                    binding.ItemId,
                    binding.AuxiliaryIndex,
                    binding.ByteOffset,
                    binding.ByteLength,
                    binding.SourceByteOffset,
                    binding.SourceByteLength,
                    binding.Representation,
                    binding.Ownership,
                    binding.OwnerArtifactRole);
    }

    private sealed record ImageConversionKey(
        string SourceSha256,
        ImageContainer SourceContainer,
        ImageContainer TargetContainer,
        int Quality,
        PreservationPolicy PreservationPolicy,
        ImageConversionSourceFacts? TrustedSourceFacts,
        GainMapBindingKey? GainMapBinding,
        ImageHdrGainMapTargetSemantic TargetHdrGainMapSemantic,
        HdrOutputPolicy HdrOutputPolicy,
        ImageTransformKind Transform);

    private sealed record VideoConversionKey(
        string SourceSha256,
        VideoContainer SourceContainer,
        VideoCodec SourceCodec,
        VideoContainer TargetContainer,
        VideoCodec TargetCodec,
        int Crf,
        bool KeepVideoStabilizationEdges,
        int TargetFps,
        bool RequireAllIntra,
        bool PreferHardwareAcceleration,
        PreservationPolicy PreservationPolicy,
        VideoConversionSourceFacts? TrustedSourceFacts);
}
