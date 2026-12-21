using System;
using System.IO;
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

        internal long GetFreeBytes() =>
            new DriveInfo(Path.GetPathRoot(_recordingPath)!).TotalFreeSpace;

        public Task<StorageInfo> GetStorageInfoAsync()
        {
            return Task.Run(GetStorageInfo);
        }

        private StorageInfo GetStorageInfo()
        {
            if (!Directory.Exists(_recordingPath))
            {
                throw new DirectoryNotFoundException(
                    $"녹화 저장 경로가 존재하지 않습니다: {_recordingPath}");
            }

            string driveRoot =
                Path.GetPathRoot(_recordingPath)
                ?? throw new InvalidOperationException(
                    "드라이브 경로를 확인할 수 없습니다.");

            DriveInfo drive = new DriveInfo(driveRoot);

            if (!drive.IsReady)
            {
                throw new IOException(
                    "저장소 드라이브가 준비되지 않았습니다.");
            }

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

            long totalBytes = drive.TotalSize;
            long freeBytes = drive.TotalFreeSpace;

            return new StorageInfo
            {
                RecordingPath = _recordingPath,
                DriveName = drive.Name,

                TotalBytes = totalBytes,
                UsedBytes = totalBytes - freeBytes,
                FreeBytes = freeBytes,

                RecordingBytes = recordingBytes,
                RecordingFileCount = recordingFileCount,
                ScanErrorCount = scanErrorCount,

                CheckedAt = DateTime.Now
            };
        }
    }
}