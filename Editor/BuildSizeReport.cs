using System;
using System.Globalization;

namespace BuildSizeAnalyzer
{
    /// <summary>
    /// JSON/CSV snapshot of one scan. Field names are a CI contract; keep them stable.
    /// </summary>
    [Serializable]
    public sealed class BuildSizeReport
    {
        public int SchemaVersion = 1;
        public string Generator = "Build Size Analyzer";
        public string ScannedAtUtc;
        public string ActiveBuildTarget;
        public bool IncludedScenesNotInBuild;
        public string AddressablesStatus;
        public BuildSizeSummary Summary = new BuildSizeSummary();
        public string[] Notes = Array.Empty<string>();
        public string[] BuildScenes = Array.Empty<string>();
        public BuildSizeAsset[] Assets = Array.Empty<BuildSizeAsset>();
        public BuildSizeDuplicateGroup[] DuplicateGroups = Array.Empty<BuildSizeDuplicateGroup>();
        public BuildSizeIssue[] Issues = Array.Empty<BuildSizeIssue>();
    }

    [Serializable]
    public sealed class BuildSizeSummary
    {
        public int IncludedAssetCount;
        public long TotalDiskBytes;
        public long TotalEstimatedMemoryBytes;
        public long ResourcesDiskBytes;
        public int ResourcesAssetCount;
        public long OnlyResourcesDependencyDiskBytes;
        public long StreamingAssetsDiskBytes;
        public long DuplicateWastedBytes;
        public int DuplicateGroupCount;
        public int ShippingDuplicateGroupCount;
        public int UncompressedTextureCount;
        public int UncompressedAudioCount;
        public int ReadWriteTextureCount;
        public int UnusedResourcesCount;
        public long UnusedResourcesDiskBytes;
        public int BuildSceneCount;
        public long TextureWarningBytes;
        public long AudioWarningBytes;
        public double ScanSeconds;
    }

    [Serializable]
    public sealed class BuildSizeAsset
    {
        public string AssetPath;
        public string Guid;
        public string AssetType;
        public long DiskBytes;
        public long EstimatedMemoryBytes = -1;
        public string Reasons;
        public string IncludedBy;
        public string Issues;
        public string Detail;
        public bool HasWarning;
    }

    [Serializable]
    public sealed class BuildSizeDuplicateGroup
    {
        public string Hash;
        public long DiskBytesEach;
        public long WastedBytes;
        public int IncludedCount;
        public bool FileNamesDiffer;
        public string[] AssetPaths = Array.Empty<string>();
        public int[] IncludedFlags = Array.Empty<int>();
    }

    [Serializable]
    public sealed class BuildSizeIssue
    {
        public string Severity;
        public string Kind;
        public string AssetPath;
        public long DiskBytes;
        public long EstimatedMemoryBytes = -1;
        public string Message;
        public string RelatedPaths;
    }

    public sealed class BuildSizeScanOptions
    {
        public bool IncludeScenesNotInBuild;
    }

    public static class BuildSizeText
    {
        public static string FormatBytes(long bytes)
        {
            if (bytes < 0)
                return "—";

            if (bytes < 1024L)
                return bytes.ToString(CultureInfo.InvariantCulture) + " B";

            string[] units = { "KB", "MB", "GB", "TB" };
            double value = bytes;
            int unit = -1;
            do
            {
                value /= 1024d;
                unit++;
            }
            while (value >= 1024d && unit < units.Length - 1);

            return value.ToString("0.00", CultureInfo.InvariantCulture) + " " + units[unit];
        }
    }
}
