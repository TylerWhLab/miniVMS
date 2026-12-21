using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static VideoMonitor.Services.RecordingRetentionService;

namespace VideoMonitor.Services;

// 상위 디렉터리의 이동과 연결 지점 변경을 막고, 검증한 파일 핸들에만 삭제를 요청한다.
internal sealed class RecordingFileGuard : IDisposable
{
    private const uint OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
    private const uint ReadAttributes = 0x80, DeleteAccess = 0x10000, GenericRead = 0x80000000;
    private readonly List<SafeFileHandle> _parents = [];
    private readonly string _path;
    private SafeFileHandle? _file;

    internal RecordingFileGuard(string root, string path)
    {
        _path = path;
        string drive = Path.GetPathRoot(root) ?? "";
        if (drive.Length != 3 || drive[1] != ':' || root == drive ||
            !Path.IsPathFullyQualified(path) || Path.GetFullPath(path) != path ||
            !IsInside(root, path) || !Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
            path[3..].Split('\\').Any(p => p.Length == 0 || p.EndsWith('.') || p.EndsWith(' ') ||
                p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) ||
            new DriveInfo(drive) is not { DriveType: DriveType.Fixed, DriveFormat: "NTFS" })
            throw new IOException("로컬 NTFS 저장소 내부의 정규 MP4 경로만 허용됩니다.");

        try
        {
            var directories = new Stack<string>();
            for (var parent = Path.GetDirectoryName(path); parent != null; parent = Path.GetDirectoryName(parent))
                directories.Push(parent);

            foreach (var directory in directories)
            {
                var handle = CreateFile(directory, ReadAttributes, FileShare.Read, 0, 3,
                    BackupSemantics | OpenReparsePoint, 0);
                _parents.Add(handle);
                if (handle.IsInvalid)
                    throw Error();
                if (!IsPlainDirectory(handle) ||
                    (File.GetAttributes(directory) & (FileAttributes.Directory | FileAttributes.ReparsePoint))
                    != FileAttributes.Directory)
                    throw new IOException("상위 연결 경로 또는 잘못된 디렉터리");
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal static bool ReferencesFile(string other, string path)
    {
        // 접근 권한 0으로 대상 내용은 열지 않고 최종 경로만 조회한다.
        using var handle = CreateFile(other, 0, FileShare.ReadWrite | FileShare.Delete, 0, 3, 0, 0);
        if (handle.IsInvalid)
        {
            if (Marshal.GetLastWin32Error() is 2 or 3)
                return false;
            throw Error();
        }
        return string.Equals(FinalPath(handle), @"\\?\" + path, StringComparison.OrdinalIgnoreCase);
    }

    // 부모가 열려 있고 마지막 파일만 ERROR_FILE_NOT_FOUND인 경우에만 부재가 확정된다.
    internal bool Open(bool forDeletion)
    {
        _file = CreateFile(_path, GenericRead | (forDeletion ? DeleteAccess : 0), FileShare.None,
            0, 3, OpenReparsePoint, 0);
        if (!_file.IsInvalid)
            return true;
        if (Marshal.GetLastWin32Error() == 2)
            return false;
        throw Error();
    }

    internal void Verify(string? stamp, long? bytes)
    {
        if (_file == null || bytes is not > 0 || RandomAccess.GetLength(_file) != bytes ||
            ReadStamp(_file, _path) != stamp)
            throw new IOException("파일 크기, 식별 정보 또는 변경 시각 불일치");
    }

    internal void DeleteVerified(string stamp, long bytes)
    {
        Verify(stamp, bytes);
        int delete = 1;
        if (!SetFileInformationByHandle(_file!, 4, ref delete, sizeof(int)))
            throw Error();
        _file!.Dispose();
        if (Open(false))
            throw new IOException("삭제 요청 후 같은 경로에 파일이 존재합니다.");
    }

    private static IOException Error()
    {
        int code = Marshal.GetLastWin32Error();
        return new IOException(new Win32Exception(code).Message, unchecked((int)0x80070000) | code);
    }

    public void Dispose()
    {
        _file?.Dispose();
        foreach (var parent in _parents)
            parent.Dispose();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, FileShare share,
        nint security, uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int type,
        ref int value, uint size);
}
