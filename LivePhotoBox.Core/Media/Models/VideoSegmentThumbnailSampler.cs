using System;
using System.Collections.Generic;

namespace LivePhotoBox.Media.Models;

/// <summary>
/// Selects evenly spaced frame indices within a segment's half-open time range
/// [startUs, endUs) from the source video's probed frame timestamps.
/// </summary>
public static class VideoSegmentThumbnailSampler
{
    public static int[] SelectSampleFrameIndices(
        IReadOnlyList<long>? framePtsUs,
        long startUs,
        long endUs,
        int maxCount)
    {
        if (framePtsUs is null || framePtsUs.Count == 0 || maxCount <= 0 || endUs <= startUs)
            return [];

        var valid = new List<int>(Math.Min(framePtsUs.Count, Math.Max(maxCount, 16)));
        for (int i = 0; i < framePtsUs.Count; i++)
        {
            long ptsUs = framePtsUs[i];
            if (ptsUs >= startUs && ptsUs < endUs)
                valid.Add(i);
        }

        int count = valid.Count;
        if (count == 0)
            return [];

        int target = Math.Min(maxCount, count);
        var result = new int[target];
        if (target == 1)
        {
            result[0] = valid[(count - 1) / 2];
            return result;
        }

        result[0] = valid[0];
        result[target - 1] = valid[count - 1];
        for (int i = 1; i < target - 1; i++)
        {
            int position = (int)Math.Round(
                (double)i * (count - 1) / (target - 1),
                MidpointRounding.AwayFromZero);
            result[i] = valid[Math.Clamp(position, i, count - 1 - (target - 1 - i))];
        }

        return result;
    }
}
