using System.Security.Cryptography;
using System.Text;

namespace VideoMonitor.Models;

internal enum AddressEdit { Keep, Replace, RemoveCredentials, ProtectLegacy }

internal static class RtspAddress
{
    private const string Prefix = "dpapi-cu-v1:";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static bool Sensitive(string value) =>
        value.Contains('@') || value.Contains('%') && Uri.UnescapeDataString(value).Contains('@') ||
        value.Contains('?');

    internal static string Store(string value)
    {
        if (!Sensitive(value)) return value;
        byte[] bytes = Utf8.GetBytes(value);
        try
        {
            return Prefix + Convert.ToBase64String(ProtectedData.Protect(bytes, null,
                DataProtectionScope.CurrentUser));
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static void Load(Camera camera, string stored)
    {
        camera.AddressLocked = false;
        camera.LegacyCredentials = false;
        if (!stored.StartsWith(Prefix, StringComparison.Ordinal))
        {
            camera.RtspUrl = stored;
            camera.LegacyCredentials = Sensitive(stored);
            return;
        }

        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(stored[Prefix.Length..]),
                null, DataProtectionScope.CurrentUser);
            try { camera.RtspUrl = Utf8.GetString(bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
        {
            camera.AddressLocked = true;
            camera.RtspUrl = "";
        }
    }

    internal static string Describe(Camera camera)
    {
        if (camera.AddressLocked) return "복호화 실패 · 원래 계정 사용 또는 주소 교체 필요";
        if (!Uri.TryCreate(camera.RtspUrl, UriKind.Absolute, out var uri) || uri.Scheme != "rtsp"
            || uri.Host.Length == 0) return "주소 확인 필요";
        if (!Sensitive(camera.RtspUrl)) return camera.RtspUrl;
        // 잘못된 구분자가 비밀번호를 호스트처럼 보이게 할 수 있어 인증 주소 전체를 숨긴다.
        return camera.LegacyCredentials ? "기존 평문 · 보호 전환 가능" : "Windows 사용자 보호 적용";
    }

    internal static string Edit(Camera? current, AddressEdit mode, string input)
    {
        if (mode == AddressEdit.Replace)
        {
            string decoded = Uri.UnescapeDataString(input);
            if (decoded.Contains("[가림]") || decoded.Contains("***@") || decoded.Contains("[RTSP 주소 생략]"))
                throw new ArgumentException("표시용 주소는 저장할 수 없습니다.");
            return input.Trim();
        }
        if (current == null || current.AddressLocked || input.Length != 0)
            throw new ArgumentException("주소 교체를 선택하고 전체 RTSP 주소를 입력하세요.");
        string original = current.RtspUrl;
        if (mode == AddressEdit.Keep || mode == AddressEdit.ProtectLegacy && current.LegacyCredentials)
            return original;
        if (mode != AddressEdit.RemoveCredentials || !Uri.TryCreate(original, UriKind.Absolute, out var uri)
            || !original.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase)
            || uri.Scheme != "rtsp" || uri.UserInfo.Length == 0 || original.Count(c => c == '@') != 1)
            throw new ArgumentException("인증을 분리할 수 없습니다. 주소 교체를 사용하세요.");
        return original.Remove("rtsp://".Length, original.IndexOf('@') + 1 - "rtsp://".Length);
    }
}
