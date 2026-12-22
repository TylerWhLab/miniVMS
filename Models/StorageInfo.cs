using System;

namespace VideoMonitor.Models
{
    public class StorageInfo
    {
        public string RecordingPath { get; set; } = "";

        public string DriveName { get; set; } = "";

        internal string VolumeId { get; set; } = "";

        public long TotalBytes { get; set; }

        public long UsedBytes { get; set; }

        public long FreeBytes { get; set; }

        public long RecordingBytes { get; set; }

        public int RecordingFileCount { get; set; }

        public int ScanErrorCount { get; set; }

        public DateTime CheckedAt { get; set; }

        public double UsedPercent =>
            TotalBytes > 0
                ? (double)UsedBytes / TotalBytes * 100
                : 0;
    }
}