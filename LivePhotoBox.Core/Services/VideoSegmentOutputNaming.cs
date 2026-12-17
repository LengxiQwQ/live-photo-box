using System;
using System.IO;

namespace LivePhotoBox.Services;

public static class VideoSegmentOutputNaming
{
    public static string FormatSegmentBaseName(string sourceVideoPath, int segmentIndex)
    {
        if (string.IsNullOrWhiteSpace(sourceVideoPath))
            throw new ArgumentException("Source video path must not be blank.", nameof(sourceVideoPath));
        if (segmentIndex < 0)
            throw new ArgumentException("Segment index must be non-negative.", nameof(segmentIndex));

        string baseName = Path.GetFileNameWithoutExtension(sourceVideoPath);
        if (string.IsNullOrWhiteSpace(baseName))
            throw new ArgumentException("Source video path must contain a file name.", nameof(sourceVideoPath));

        return $"{baseName}_片段{segmentIndex + 1:D2}";
    }

    public static string AllocateSegmentDirectory(string outputDirectory, string segmentBaseName)
    {
        if (outputDirectory is null)
            throw new ArgumentNullException(nameof(outputDirectory));
        if (string.IsNullOrWhiteSpace(outputDirectory))
            throw new ArgumentException("Output directory must not be blank.", nameof(outputDirectory));
        if (segmentBaseName is null)
            throw new ArgumentNullException(nameof(segmentBaseName));
        if (string.IsNullOrWhiteSpace(segmentBaseName))
            throw new ArgumentException("Segment base name must not be blank.", nameof(segmentBaseName));

        string root = Path.GetFullPath(outputDirectory);
        for (int suffix = 1; suffix <= 998; suffix++)
        {
            string name = suffix == 1 ? segmentBaseName : $"{segmentBaseName}_{suffix}";
            string candidate = Path.Combine(root, name);
            if (!Directory.Exists(candidate) && !File.Exists(candidate))
                return candidate;
        }

        return Path.Combine(root, $"{segmentBaseName}_{Guid.NewGuid():N}");
    }

    public static (string ImagePath, string VideoPath) BuildSegmentFilePaths(string segmentDirectory)
    {
        if (string.IsNullOrWhiteSpace(segmentDirectory))
            throw new ArgumentException("Segment directory must not be blank.", nameof(segmentDirectory));

        string folder = Path.GetFullPath(segmentDirectory);
        string name = Path.GetFileName(folder);
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Segment directory must contain a folder name.", nameof(segmentDirectory));

        return (Path.Combine(folder, name + ".jpg"), Path.Combine(folder, name + ".MOV"));
    }
}
