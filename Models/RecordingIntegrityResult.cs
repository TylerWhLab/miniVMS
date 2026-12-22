namespace VideoMonitor.Models
{
    internal sealed class RecordingIntegrityResult
    {
        public List<RecordingIntegrityItem> Items { get; } = new();
        public List<RecordingIntegrityItem> Issues { get; } = new();
        public Dictionary<IntegrityStatus, int> Counts { get; } =
            Enum.GetValues<IntegrityStatus>().ToDictionary(status => status, _ => 0);

        public int Skipped { get; set; }

        public void Add(RecordingIntegrityItem item)
        {
            Items.Add(item);
            Counts[item.Status]++;
            if (item.Status is not (IntegrityStatus.NORMAL or IntegrityStatus.ACTIVE))
                Issues.Add(item);
        }
    }
}
