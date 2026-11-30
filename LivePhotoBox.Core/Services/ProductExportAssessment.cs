using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Protocols.Cleaning;

namespace LivePhotoBox.Services;

// Assess before publication. Unknown vendor-private preservation is outside the
// A/B contract and alone is not a reason to quarantine an otherwise valid export.
internal static class ProductExportAssessment
{
    internal static IReadOnlyList<string> Warnings(NeutralMediaBundle bundle,
        IEnumerable<NotCarriedItem>? notes = null, bool usesCoverBinding = true)
    {
        var warnings = new List<string>();
        if (bundle.Semantics.Orientation.PrimaryImage.RotationEvidence == NeutralEvidenceState.Unknown)
            warnings.Add(ResourceService.GetString("ProductWarning_UnknownDirection"));
        if (usesCoverBinding && bundle.Semantics.Timing.EvidenceState == NeutralEvidenceState.Unknown)
            warnings.Add(ResourceService.GetString("ProductWarning_UnknownCover"));
        // Normal HDR to SDR tone-mapping/transcoding (Outcome == Degraded / DegradedToSdr)
        // is expected for SDR targets and must not quarantine. Only genuine loss triggers warning.
        if (bundle.PreparationExecution?.Image?.Truth.HdrGainMap == ConversionComponentOutcome.Lost ||
            bundle.PreparationExecution?.Videos?.Any(video => video.Truth.HdrGainMap == ConversionComponentOutcome.Lost) == true)
            warnings.Add(ResourceService.GetString("ProductWarning_Hdr"));
        if (bundle.PreparationExecution?.Videos?.Any(v => v.DroppedAuxVideoTracks > 0 || v.DroppedOtherTracks > 0) == true)
            warnings.Add(ResourceService.GetString("ProductWarning_UncarriedVideoAssets"));
        if (bundle.PreparationExecution?.Image?.Truth.ColorIcc is ConversionComponentOutcome.Degraded or ConversionComponentOutcome.Lost ||
            bundle.PreparationExecution?.Videos?.Any(v => v.Truth.ColorIcc is ConversionComponentOutcome.Degraded or ConversionComponentOutcome.Lost) == true)
            warnings.Add(ResourceService.GetString("ProductWarning_Color"));
        if (bundle.PreparationExecution?.Videos?.Any(v =>
            v.Truth.Audio is ConversionComponentOutcome.Degraded or ConversionComponentOutcome.Lost) == true)
            warnings.Add(ResourceService.GetString("ProductWarning_AudioConverted"));
        warnings.AddRange((notes ?? [])
            .Where(n => !string.IsNullOrWhiteSpace(n.Reason) &&
                        n.Outcome is PreservationOutcome.Unsupported or PreservationOutcome.PartiallyPreserved)
            .Select(n => n.Reason));
        return warnings.Distinct().ToArray();
    }

    internal static string IsolationDirectory(string requestedDirectory, Guid operationId)
    {
        string folderName = ResourceService.GetString("OutputDir_Quarantined");
        if (string.IsNullOrWhiteSpace(folderName)) folderName = "Quarantine";
        return Path.Combine(Path.GetFullPath(requestedDirectory), folderName);
    }

    internal static string Details(IReadOnlyList<string> warnings, string? directory) =>
        ResourceService.GetString("ProductOutcome_Warning") + Environment.NewLine +
        string.Join(Environment.NewLine, warnings) +
        (directory is not null ? Environment.NewLine + ResourceService.GetString("ProductWarning_Isolation") + ": " + directory : string.Empty);
}
