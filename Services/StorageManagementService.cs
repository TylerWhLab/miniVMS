using System;
using System.IO;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using VideoMonitor.Models;

namespace VideoMonitor.Services
{
    public class StorageManagementService
    {
        private readonly string _recordingPath;

        public StorageManagementService(string recordingPath)
        {
            _recordingPath = Path.GetFullPath(recordingPath);
        }

        internal string RecordingPath => _recordingPath;

        internal long GetFreeBytes() => GetDiskInfo().FreeBytes;

        internal StorageManagementService(string recordingPath, Func<StorageInfo> readDisk)
            : this(recordingPath) => _readDisk = readDisk;

        private readonly Func<StorageInfo>? _readDisk;

        internal (long? Free, string? Error) Measure(RecordingRetentionPolicy policy)
        {
            try
            {
                var disk = GetDiskInfo();
                return (disk.FreeBytes, policy.SpaceError(disk));
            }
            catch (Exception)
            {
                return (null, "여유 공간 조회 실패");
            }
        }

        public Task<StorageInfo> GetStorageInfoAsync()
        {
            return Task.Run(() => ScanRecordings(GetDiskInfo()));
        }

        internal Task<StorageInfo> GetRecordingStatsAsync()
        {
            return Task.Run(() => ScanRecordings(new StorageInfo { RecordingPath = _recordingPath }));
        }

        // 드라이브 문자만 사용하면 하위 볼륨 탑재 폴더의 용량을 잘못 읽을 수 있다.
        internal StorageInfo GetDiskInfo()
        {
            if (!Directory.Exists(_recordingPath))
                throw new DirectoryNotFoundException("녹화 저장 경로가 없거나 접근할 수 없습니다.");
            if (_readDisk != null)
            {
                var sample = _readDisk();
                if (sample.VolumeId.Length == 0) sample.VolumeId = sample.DriveName;
                return sample;
            }

            string directory = Path.TrimEndingDirectorySeparator(_recordingPath);
            if (!Path.EndsInDirectorySeparator(directory))
                directory += Path.DirectorySeparatorChar;

            var volume = new StringBuilder(32768);
            if (!GetVolumePathName(directory, volume, (uint)volume.Capacity) || volume.Length == 0 ||
                !GetDiskFreeSpaceEx(directory, out long free, out long total, out _))
                throw new IOException("저장소 볼륨 조회 실패", new Win32Exception(Marshal.GetLastWin32Error()));

            if (total <= 0 || free < 0 || free > total)
                throw new IOException("디스크 용량을 확인할 수 없습니다.");

            var id = new StringBuilder(128);
            bool identified = GetVolumeNameForVolumeMountPoint(volume.ToString(), id, (uint)id.Capacity);
            return new StorageInfo
            {
                RecordingPath = _recordingPath,
                DriveName = volume.ToString(),
                VolumeId = identified ? id.ToString() : "",
                TotalBytes = total,
                UsedBytes = total - free,
                FreeBytes = free,
                CheckedAt = DateTime.Now
            };
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetVolumeNameForVolumeMountPoint(string mount, StringBuilder name, uint size);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetVolumePathName(string path, StringBuilder volume, uint size);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetDiskFreeSpaceEx(string path, out long available, out long total, out long free);

        private StorageInfo ScanRecordings(StorageInfo info)
        {
            long recordingBytes = 0;
            int recordingFileCount = 0;
            int scanErrorCount = 0;

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = false,
                AttributesToSkip = FileAttributes.ReparsePoint
            };

            foreach (string filePath in Directory.EnumerateFiles(
                _recordingPath,
                "*.mp4",
                options))
            {
                try
                {
                    FileInfo fileInfo = new FileInfo(filePath);

                    recordingBytes += fileInfo.Length;
                    recordingFileCount++;
                }
                catch (IOException)
                {
                    scanErrorCount++;
                }
                catch (UnauthorizedAccessException)
                {
                    scanErrorCount++;
                }
            }

            info.RecordingBytes = recordingBytes;
            info.RecordingFileCount = recordingFileCount;
            info.ScanErrorCount = scanErrorCount;
            info.CheckedAt = DateTime.Now;
            return info;
        }
    }
}
