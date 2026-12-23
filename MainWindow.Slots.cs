using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LibVLCSharp.WPF;
using VideoMonitor.Models;
using VideoMonitor.Services;

namespace VideoMonitor;

public partial class MainWindow
{
    // 화면과 슬롯 번호의 수명은 창과 같다. 카메라와 플레이어는 교체할 수 있다.
    private sealed class Slot(int number, Border border, VideoView view, TextBlock title,
        TextBlock status, TextBlock rec)
    {
        internal int Number => number;
        internal Border Border => border;
        internal VideoView View => view;
        internal TextBlock Status => status;
        internal Camera? Camera;
        internal CameraStreamSession? Session;
        internal bool Changing;
        internal string? Error;

        internal void Refresh()
        {
            title.Text = $"{number}  |  {Camera?.DisplayName ?? "빈 슬롯"}";
            title.ToolTip = title.Text;
            var health = Camera?.Health;
            var retry = Camera?.Reconnect;
            Status.Text = Changing ? "●  이전 연결 정리 중" : Error ?? (health == null
                ? Camera == null ? "●  비어 있음" : "●  연결 중지"
                : $"●  {health.StatusText}   {health.DurationText}   {retry?.Label}");
            Status.TextTrimming = TextTrimming.CharacterEllipsis;
            Status.ToolTip = $"{Status.Text}\n{health?.StatusDetail}\n{retry?.Detail}";
            Status.Foreground = Error != null ? Brushes.Salmon : health?.Status switch
            {
                CameraHealthStatus.ONLINE => Brushes.LightGreen,
                CameraHealthStatus.CONNECTING => Brushes.LightSkyBlue,
                CameraHealthStatus.BUFFERING => Brushes.Gold,
                CameraHealthStatus.STALLED or CameraHealthStatus.OFFLINE or CameraHealthStatus.ERROR => Brushes.Salmon,
                _ => Brushes.LightGray
            };
            rec.Text = Camera?.RecordingLabel ?? "";
            rec.Foreground = Camera?.Recording == true ? Brushes.Red : Brushes.LightGray;
            rec.ToolTip = "해당 카메라의 녹화 프로세스 상태입니다. 영상 유입이나 DB 등록을 보장하지 않습니다.";
        }
    }

    private readonly SemaphoreSlim _slotGate = new(1, 1);
    private readonly Slot[] _slots;
    private Slot? FindSlot(string id) => _slots.FirstOrDefault(s =>
        StringComparer.OrdinalIgnoreCase.Equals(s.Camera?.CameraId, id));

    private void SyncSlots()
    {
        foreach (var slot in _slots)
        {
            if (slot.Changing) continue;
            if (slot.Camera != null && !_observedCameras.Contains(slot.Camera))
            {
                // 관리 창은 DB 삭제 전 플레이어 종료를 먼저 확인한다.
                if (slot.Session != null)
                {
                    slot.Session.UpdateCamera(null);
                    slot.Error = "등록 해제 · 교체 시 정리 필요";
                    continue;
                }
                if (_isSingleView && slot.Border.Visibility == Visibility.Visible) SetQuadView();
                slot.Camera = null;
                slot.Error = null;
            }
            slot.Session?.UpdateCamera(slot.Camera);
        }
        // 기존 배정은 유지하고 빈 자리만 채운다. 자동 연결은 하지 않는다.
        foreach (var camera in _observedCameras.OrderBy(c => c.CameraId, StringComparer.OrdinalIgnoreCase))
        {
            var empty = _slots.FirstOrDefault(s => s.Camera == null && !s.Changing);
            if (empty == null) break;
            if (FindSlot(camera.CameraId) == null) empty.Camera = camera;
        }
        foreach (var slot in _slots) slot.Refresh();
        UpdateSelectedTile(SelectedCamera?.CameraId);
    }

    // 관리 창에서 주소 변경·삭제 전에 호출한다. DB 실패 시 기존 배정은 연결 중지 상태로 남는다.
    internal async Task<bool> PrepareCameraChangeAsync(Camera camera)
    {
        if (_isClosing) return false;
        var slot = FindSlot(camera.CameraId);
        if (slot?.Session == null) return true;
        if (MessageBox.Show(_settingsDialog ?? this,
            "이 카메라의 관제 연결과 재접속을 종료합니다. 변경에 실패해도 다시 연결해야 합니다. 계속하시겠습니까?",
            "관제 중지", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            != MessageBoxResult.Yes) return false;
        return await AssignSlotAsync(slot.Number, camera, camera, disconnect: true);
    }

    internal async Task<bool> AssignSlotAsync(int number, Camera camera, Camera? expected, bool disconnect = false)
    {
        if (_isClosing || number < 1 || number > _slots.Length) return false;
        var slot = _slots[number - 1];
        await _slotGate.WaitAsync();
        try
        {
            if (_isClosing || slot.Camera != expected || !_observedCameras.Contains(camera)) return false;
            if (FindSlot(camera.CameraId) is { } assigned && assigned != slot) return false;
            if (slot.Camera == camera && !disconnect) return true;
            slot.Changing = true;
            slot.Refresh();
            if (slot.Session != null)
            {
                await slot.Session.DisposeAsync();
                slot.Session = null;
            }
            if (_isClosing || !_observedCameras.Contains(camera)) return false;
            slot.Camera = camera;
            slot.Error = null;
            camera.Health = null;
            camera.Reconnect = null;
            if (_isSingleView && SelectedCamera == camera) SetSingleCameraView(camera.CameraId);
            UpdateSelectedTile(SelectedCamera?.CameraId);
            return true;
        }
        catch (Exception ex)
        {
            slot.Error = $"교체 실패 · 이전 세션 정리 미확인 ({ex.GetType().Name})";
            AddLog("ERROR", slot.Error);
            return false;
        }
        finally
        {
            slot.Changing = false;
            _slotGate.Release();
            if (!_isClosing)
            {
                _listChanged = true;
                QueueCameraRefresh();
            }
        }
    }

    private async Task PlayCameraStreamAsync(Camera camera)
    {
        if (_isClosing || _libVlc == null) return;
        if (_listChanged) SyncCameras();
        var slot = FindSlot(camera.CameraId);
        if (slot == null)
        {
            slot = TargetSlot.SelectedIndex > 0 ? _slots[TargetSlot.SelectedIndex - 1]
                : _slots.FirstOrDefault(s => s.Camera == null);
            if (slot == null)
            {
                MessageBox.Show(this, "관제 슬롯 4개가 모두 사용 중입니다. 왼쪽에서 교체할 슬롯 번호를 선택하세요.");
                return;
            }
            var previous = slot.Camera;
            if (previous != null && MessageBox.Show(this,
                $"슬롯 {slot.Number}의 {previous.DisplayName} 관제를 종료하고 {camera.DisplayName}을 연결할까요?\n녹화는 유지됩니다.",
                "관제 슬롯 교체", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
                != MessageBoxResult.Yes) return;
            if (!await AssignSlotAsync(slot.Number, camera, previous))
            {
                AddLog("WARNING", "슬롯 상태가 변경되었거나 정리되지 않았습니다. 배정을 확인하세요.");
                return;
            }
            TargetSlot.SelectedIndex = 0;
        }
        if (_isClosing || slot.Changing || slot.Session?.IsStopping == true ||
            slot.Camera != camera || !_observedCameras.Contains(camera)) return;
        try
        {
            slot.Session ??= new CameraStreamSession(camera.CameraId, slot.View, _libVlc, _watchdog, _reconnect,
                current => !_isClosing && !slot.Changing && slot.Camera == current && _observedCameras.Contains(current));
            slot.Error = null;
            await slot.Session.StartAsync(camera);
        }
        catch (Exception ex)
        {
            if (_isClosing || slot.Camera != camera || slot.Changing) return;
            slot.Error = $"관제 연결 실패 ({ex.GetType().Name})";
            AddLog("ERROR", $"{camera.CameraId} {slot.Error}");
            QueueCameraRefresh();
        }
    }
}
