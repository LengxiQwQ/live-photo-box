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
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly object _lifecycleGate = new();
    private readonly Dictionary<BundleKey, Task<NeutralPreparationAttempt>> _bundleCache = new();
    private readonly Dictionary<ImageConversionKey, Task<ImageConversionResult>> _imageCache = new();
    private readonly Dictionary<VideoConversionKey, Task<VideoConversionResult>> _videoCache = new();
    private readonly List<Task> _activeTasks = new();
    private readonly List<Task<NeutralPreparationAttempt>> _trackedBundles = new();

    private long _bundleHits;
    private long _bundleMisses;
    private long _imageHits;
    private long _imageMisses;
    private long _videoHits;
    private long _videoMisses;
    private int _activeOperations;
    private bool _disposing;
    private bool _resourcesDisposed;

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

        string normalizedPrimary = Path.GetFullPath(primaryPath);
        string? normalizedSecondary = string.IsNullOrEmpty(secondaryPath) ? null : Path.GetFullPath(secondaryPath);
        var (primaryLength, primaryWriteTicks) = TryReadFileStamp(normalizedPrimary);
        var (secondaryLength, secondaryWriteTicks) = TryReadFileStamp(normalizedSecondary);
        string? hardwarePreference = HardwareService.GetVideoHardwarePreference();
        var key = new BundleKey(
            normalizedPrimary,
            normalizedSecondary,
            primaryLength,
            primaryWriteTicks,
            secondaryLength,
            secondaryWriteTicks,
            hardwarePreference,
            selectionIntent,
            preservationPolicy,
            requirement);

        Task<NeutralPreparationAttempt> task;
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_disposing, this);
            if (token.IsCancellationRequested)
            {
                return Task.FromResult(new NeutralPreparationAttempt(
                    null,
                    new OperationCanceledException(token),
                    ProductOperationStage.Inspection));
            }
            if (_bundleCache.TryGetValue(key, out Task<NeutralPreparationAttempt>? existing))
            {
                Interlocked.Increment(ref _bundleHits);
                task = existing;
            }
            else
            {
                Interlocked.Increment(ref _bundleMisses);
                CancellationToken cacheToken = _lifetimeCts.Token;
                _activeOperations++;
                task = RunTrackedBundleAsync(
                    key,
                    () =>
                    {
                        var service = new NeutralMediaService(this);
                        return selectionIntent == SelectionIntent.UserComposition && !string.IsNullOrEmpty(normalizedSecondary)
                            ? service.TryCreateCompositionBundleAsync(
                                normalizedPrimary, normalizedSecondary, _workspace, requirement, preservationPolicy, cacheToken)
                            : service.TryCreateNeutralBundleAsync(
                                normalizedPrimary, normalizedSecondary, _workspace, requirement, preservationPolicy, cacheToken);
                    });
                _bundleCache[key] = task;
                _activeTasks.Add(task);
                _trackedBundles.Add(task);
            }
        }

        return AwaitBundleAsync(task, token);
    }

    private async Task<NeutralPreparationAttempt> RunTrackedBundleAsync(
        BundleKey key,
        Func<Task<NeutralPreparationAttempt>> work)
    {
        try
        {
            NeutralPreparationAttempt result = await work().ConfigureAwait(false);
            if (!result.Succeeded)
            {
                lock (_lifecycleGate)
                {
                    if (_bundleCache.TryGetValue(key, out var current) && current.IsCompleted)
                        _bundleCache.Remove(key);
                }
            }
            return result;
        }
        catch
        {
            lock (_lifecycleGate)
            {
                _bundleCache.Remove(key);
            }
            throw;
        }
        finally
        {
            ReleaseTrackedOperation();
        }
    }

    private static async Task<NeutralPreparationAttempt> AwaitBundleAsync(
        Task<NeutralPreparationAttempt> task,
        CancellationToken callerToken)
    {
        try
        {
            return await task.WaitAsync(callerToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            return new NeutralPreparationAttempt(
                null,
                new OperationCanceledException(callerToken),
                ProductOperationStage.Inspection);
        }
    }

    internal Task<ImageConversionResult> ConvertImageAsync(
        ImageConverter converter,
        ImageConversionRequest request,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(converter);
        ArgumentNullException.ThrowIfNull(request);

        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_disposing, this);
        }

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

        Task<ImageConversionResult> task;
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_disposing, this);
            if (_imageCache.TryGetValue(key, out Task<ImageConversionResult>? existing))
            {
                Interlocked.Increment(ref _imageHits);
                task = existing;
            }
            else
            {
                Interlocked.Increment(ref _imageMisses);
                CancellationToken cacheToken = _lifetimeCts.Token;
                _activeOperations++;
                task = RunTrackedMediaAsync(
                    _imageCache,
                    key,
                    () => converter.TryConvertAsync(request with { TargetDirectory = _workspace.RootDirectory }, cacheToken),
                    static result => result.Success && result.OutputArtifact is not null);
                _imageCache[key] = task;
                _activeTasks.Add(task);
            }
        }

        return AwaitMediaConversionAsync(task, () => converter.TryConvertAsync(request, token), token);
    }

    internal Task<VideoConversionResult> ConvertVideoAsync(
        VideoConverter converter,
        VideoConversionRequest request,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(converter);
        ArgumentNullException.ThrowIfNull(request);

        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_disposing, this);
        }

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
            HardwareService.GetVideoHardwarePreference(),
            request.PreservationPolicy,
            request.TrustedSourceFacts);

        Task<VideoConversionResult> task;
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_disposing, this);
            if (_videoCache.TryGetValue(key, out Task<VideoConversionResult>? existing))
            {
                Interlocked.Increment(ref _videoHits);
                task = existing;
            }
            else
            {
                Interlocked.Increment(ref _videoMisses);
                CancellationToken cacheToken = _lifetimeCts.Token;
                _activeOperations++;
                task = RunTrackedMediaAsync(
                    _videoCache,
                    key,
                    () => converter.TryConvertAsync(request with { TargetDirectory = _workspace.RootDirectory }, cacheToken),
                    static result => result.Success && result.OutputArtifact is not null);
                _videoCache[key] = task;
                _activeTasks.Add(task);
            }
        }

        return AwaitMediaConversionAsync(task, () => converter.TryConvertAsync(request, token), token);
    }

    private async Task<TResult> RunTrackedMediaAsync<TKey, TResult>(
        Dictionary<TKey, Task<TResult>> cache,
        TKey key,
        Func<Task<TResult>> work,
        Func<TResult, bool> isSuccess)
        where TKey : notnull
    {
        try
        {
            TResult result = await work().ConfigureAwait(false);
            if (!isSuccess(result))
            {
                lock (_lifecycleGate)
                {
                    cache.Remove(key);
                }
            }
            return result;
        }
        catch
        {
            lock (_lifecycleGate)
            {
                cache.Remove(key);
            }
            throw;
        }
        finally
        {
            ReleaseTrackedOperation();
        }
    }

    private static async Task<TResult> AwaitMediaConversionAsync<TResult>(
        Task<TResult> task,
        Func<Task<TResult>> onCallerCancelled,
        CancellationToken callerToken)
    {
        try
        {
            return await task.WaitAsync(callerToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            return await onCallerCancelled().ConfigureAwait(false);
        }
    }

    private void ReleaseTrackedOperation()
    {
        List<Task<NeutralPreparationAttempt>>? bundlesToDispose = null;
        lock (_lifecycleGate)
        {
            if (_activeOperations > 0) _activeOperations--;
            if (_disposing && _activeOperations == 0 && !_resourcesDisposed)
            {
                _resourcesDisposed = true;
                bundlesToDispose = new List<Task<NeutralPreparationAttempt>>(_trackedBundles);
                _trackedBundles.Clear();
                _activeTasks.Clear();
            }
        }
        if (bundlesToDispose != null)
            DisposeOwnedResources(bundlesToDispose);
    }

    private void DisposeOwnedResources(List<Task<NeutralPreparationAttempt>> bundles)
    {
        foreach (var task in bundles)
        {
            if (task.IsCompletedSuccessfully)
            {
                try { task.Result.Bundle?.PrimaryImage.CompoundPrimary?.Dispose(); } catch { }
            }
        }
        try { _workspace.Dispose(); } catch { }
        try { _lifetimeCts.Dispose(); } catch { }
    }

    public void Dispose()
    {
        Task[] inFlight;
        List<Task<NeutralPreparationAttempt>>? immediateDisposeBundles = null;
        lock (_lifecycleGate)
        {
            if (_disposing) return;
            _disposing = true;
            _bundleCache.Clear();
            _imageCache.Clear();
            _videoCache.Clear();
            inFlight = _activeTasks.ToArray();
            if (_activeOperations == 0 && !_resourcesDisposed)
            {
                _resourcesDisposed = true;
                immediateDisposeBundles = new List<Task<NeutralPreparationAttempt>>(_trackedBundles);
                _trackedBundles.Clear();
                _activeTasks.Clear();
            }
        }

        if (immediateDisposeBundles != null)
        {
            try { _lifetimeCts.Cancel(); } catch { }
            DisposeOwnedResources(immediateDisposeBundles);
            return;
        }

        try { _lifetimeCts.Cancel(); } catch { }
        if (inFlight.Length > 0)
        {
            try { Task.WhenAll(inFlight).Wait(TimeSpan.FromSeconds(5)); } catch { }
        }
        // If all tasks finished during the wait, ReleaseTrackedOperation already disposed resources;
        // check once more in case the final decrement happened concurrently before _disposing became visible.
        List<Task<NeutralPreparationAttempt>>? postWaitBundles = null;
        lock (_lifecycleGate)
        {
            if (_activeOperations == 0 && !_resourcesDisposed)
            {
                _resourcesDisposed = true;
                postWaitBundles = new List<Task<NeutralPreparationAttempt>>(_trackedBundles);
                _trackedBundles.Clear();
                _activeTasks.Clear();
            }
        }
        if (postWaitBundles != null)
            DisposeOwnedResources(postWaitBundles);
    }

    private static (long Length, long LastWriteTicks) TryReadFileStamp(string? path)
    {
        if (string.IsNullOrEmpty(path)) return (0, 0);
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc.Ticks) : (-1, -1);
        }
        catch
        {
            return (-1, -1);
        }
    }

    private sealed class BundleKey : IEquatable<BundleKey>
    {
        public string PrimaryPath { get; }
        public string? SecondaryPath { get; }
        public long PrimaryLength { get; }
        public long PrimaryWriteTicks { get; }
        public long SecondaryLength { get; }
        public long SecondaryWriteTicks { get; }
        public string? HardwarePreference { get; }
        public SelectionIntent SelectionIntent { get; }
        public PreservationPolicy PreservationPolicy { get; }
        public MediaFormatRequirement Requirement { get; }

        public BundleKey(
            string primaryPath,
            string? secondaryPath,
            long primaryLength,
            long primaryWriteTicks,
            long secondaryLength,
            long secondaryWriteTicks,
            string? hardwarePreference,
            SelectionIntent selectionIntent,
            PreservationPolicy preservationPolicy,
            MediaFormatRequirement requirement)
        {
            PrimaryPath = primaryPath;
            SecondaryPath = secondaryPath;
            PrimaryLength = primaryLength;
            PrimaryWriteTicks = primaryWriteTicks;
            SecondaryLength = secondaryLength;
            SecondaryWriteTicks = secondaryWriteTicks;
            HardwarePreference = hardwarePreference;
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
                && PrimaryLength == other.PrimaryLength
                && PrimaryWriteTicks == other.PrimaryWriteTicks
                && SecondaryLength == other.SecondaryLength
                && SecondaryWriteTicks == other.SecondaryWriteTicks
                && string.Equals(HardwarePreference, other.HardwarePreference, StringComparison.OrdinalIgnoreCase)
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
            hash.Add(PrimaryLength);
            hash.Add(PrimaryWriteTicks);
            hash.Add(SecondaryLength);
            hash.Add(SecondaryWriteTicks);
            hash.Add(HardwarePreference, StringComparer.OrdinalIgnoreCase);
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
        string? HardwarePreference,
        PreservationPolicy PreservationPolicy,
        VideoConversionSourceFacts? TrustedSourceFacts);
}
