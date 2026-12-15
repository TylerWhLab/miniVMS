
namespace VideoMonitor.Models
{
    // 녹화 파일 1개
    public class Recording
    {
        public long RecordingId { get; set; }

        public string CameraId { get; set; } = "";

        public string FilePath { get; set; } = "";

        public DateTimeOffset StartedAt { get; set; }

        public DateTimeOffset EndedAt { get; set; }

        public int DurationSeconds { get; set; }

        public long FileSizeBytes { get; set; }

        public string Status { get; set; } = "COMPLETED";

        public string? ErrorMessage { get; set; }

        public DateTimeOffset CreatedAt { get; set; }
    }
}
