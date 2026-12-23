
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using VideoMonitor.Models;
using VideoMonitor.Services; // DB 연결

namespace VideoMonitor
{
    /* 카메라를 등록하고 수정
     * 카메라 등록: ObservableCollection.Add()
     * 카메라 수정: 객체 속성 변경
     * 카메라 삭제: ObservableCollection.Remove()
     * 건물 변경: 기존 그룹에서 제거하고 새로운 그룹에 등록
     */
    public partial class CameraManagementWindow : Window
    {
        public ObservableCollection<CameraGroup> CameraGroups { get; }

        public ObservableCollection<Camera> CameraItems { get; }

        private Camera? _selectedCamera;

        // 메인 화면에 이벤트 전달
        // LogGenerated?.Invoke(""); 를 통해 전달할 수 있음
        // public : 클래스 외부에서 접근
        // event : 이벤트 멤버로 지정, 외부에서 이벤트를 직접 실행(invoke)하거나 덮어쓰기(=) 못하도록 보호
        // Action : 반환값이 없는 메서드를 담을 수 있는 기본 델리게이트(generic delegate), 이 메서드의 인자의 타입은 string -> C의 함수 포인터 같은 역할
        //          이벤트를 감지한 다른 클래스에서 메서드를 구현함
        // ? : nullable : 이벤트 구독자가 없으면 null 값을 가질 수 있음
        public event Action<string>? LogGenerated;

        private readonly DatabaseService _databaseService; // DB 연동

        private readonly RecordingManager? _recordings;

        public CameraManagementWindow(
            ObservableCollection<CameraGroup> cameraGroups,
            DatabaseService databaseService, RecordingManager? recordings = null)
        {
            CameraGroups = cameraGroups;

            _databaseService = databaseService;
            _recordings = recordings;
            Closing += (_, e) => { if (!IsEnabled) e.Cancel = true; };

            CameraItems = new ObservableCollection<Camera>(
                CameraGroups.SelectMany(g => g.Cameras));

            InitializeComponent();

            DataContext = this;

            if (CameraGroups.Count > 0)
                GroupList.SelectedIndex = BuildingComboBox.SelectedIndex = 0;
        }

        private static string ManagementError(Exception ex) => ex switch
        {
            Npgsql.PostgresException { SqlState: "23505" } => "같은 이름 또는 ID가 이미 존재합니다.",
            Npgsql.PostgresException { SqlState: "23503" } => "소속 카메라 또는 참조 이력이 있어 삭제할 수 없습니다.",
            Npgsql.PostgresException { SqlState: "23502" } => "선택한 그룹이 변경되었습니다. 앱을 다시 열어 확인하세요.",
            Npgsql.PostgresException { SqlState: "22001" } => "입력 길이를 확인하세요.",
            ArgumentException or InvalidOperationException => DatabaseService.SafeLog(ex.Message),
            System.IO.IOException or System.IO.InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException => "녹화 등록 대기 상태를 확인할 수 없습니다.",
            _ => $"DB 연결과 입력값을 확인하세요. ({ex.GetType().Name})"
        };

        private void GroupList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (GroupNameBox != null) GroupNameBox.Text = (GroupList.SelectedItem as CameraGroup)?.Name ?? "";
        }

        private async void Group_Click(object sender, RoutedEventArgs e)
        {
            if (Owner is MainWindow { IsShuttingDown: true }) return;
            var selected = GroupList.SelectedItem as CameraGroup;
            var name = GroupNameBox.Text.Trim();
            if (sender != CreateGroup && selected == null)
            {
                MessageBox.Show(this, "그룹을 선택하세요.");
                return;
            }
            if (sender == DeleteGroup)
            {
                if (selected!.Cameras.Count != 0)
                {
                    MessageBox.Show(this, "소속 카메라를 다른 그룹으로 먼저 이동하세요.");
                    return;
                }
                if (MessageBox.Show(this, $"빈 그룹 ‘{selected.Name}’을 삭제하시겠습니까?", "그룹 삭제",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                    return;
            }
            else if (CameraGroups.Any(g => (sender == CreateGroup || g != selected) &&
                string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show(this, "같은 그룹 이름이 있습니다.");
                return;
            }
            if (!IsVisible || Owner is MainWindow { IsShuttingDown: true }) return;

            IsEnabled = false;
            try
            {
                if (sender == CreateGroup)
                {
                    var created = await _databaseService.CreateGroupAsync(name);
                    CameraGroups.Add(created);
                    GroupList.SelectedItem = created;
                    if (_selectedCamera == null) BuildingComboBox.SelectedItem = created;
                }
                else if (sender == RenameGroup)
                {
                    await _databaseService.RenameGroupAsync(selected!, name);
                    GroupNameBox.Text = selected!.Name;
                }
                else
                {
                    int index = GroupList.SelectedIndex;
                    await _databaseService.DeleteGroupAsync(selected!);
                    CameraGroups.Remove(selected!);
                    GroupList.SelectedIndex = Math.Min(index, CameraGroups.Count - 1);
                    if (BuildingComboBox.SelectedIndex < 0) BuildingComboBox.SelectedItem = GroupList.SelectedItem;
                }
                LogGenerated?.Invoke("카메라 그룹 변경 완료");
            }
            catch (Exception ex) { MessageBox.Show(this, ManagementError(ex), "그룹 변경 실패"); }
            finally
            {
                IsEnabled = true;
                if (Owner is MainWindow { IsShuttingDown: true }) Close();
            }
        }

        private void NewCamera_Click(object sender, RoutedEventArgs e) => ResetForm();

        // 카메라 선택
        private void CameraGrid_SelectionChanged(
            object sender,
            SelectionChangedEventArgs e)
        {
            _selectedCamera = CameraGrid.SelectedItem as Camera;

            if (_selectedCamera == null)
                return;

            CameraIdBox.IsReadOnly = true;
            AddCamera.IsEnabled = false;
            CameraIdBox.Text = _selectedCamera.CameraId;
            CameraNameBox.Text = _selectedCamera.Name;
            IpAddressBox.Text = _selectedCamera.IpAddress;
            ShowAddress(_selectedCamera);

            BuildingComboBox.SelectedItem =
                CameraGroups.FirstOrDefault(
                    g => g.Cameras.Contains(_selectedCamera));
        }

        private void ShowAddress(Camera camera)
        {
            RtspUrlBox.Clear();
            AddressMode.SelectedIndex = (int)AddressEdit.Keep;
            RtspUrlBox.IsEnabled = false;
            AddressStatus.Text = RtspAddress.Describe(camera);
        }

        private void AddressMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (RtspUrlBox == null) return;
            RtspUrlBox.Clear();
            RtspUrlBox.IsEnabled = AddressMode.SelectedIndex == (int)AddressEdit.Replace;
        }

        // 입력값 확인
        private bool TryReadForm(
            out string cameraId,
            out string name,
            out CameraGroup? group, out string address, bool adding)
        {
            address = "";
            cameraId = CameraIdBox.Text.Trim();
            name = CameraNameBox.Text.Trim();

            group = BuildingComboBox.SelectedItem as CameraGroup;

            if (!RecordingService.ValidCameraId(cameraId))
            {
                MessageBox.Show("카메라 ID는 경로 기호 없는 폴더 이름으로 입력하세요.");
                return false;
            }

            if (new[] { name, IpAddressBox.Text }.Any(text => text.Contains("rtsp", StringComparison.OrdinalIgnoreCase) &&
                DiagnosticText.Redact(text) != text))
            {
                MessageBox.Show("인증 주소는 RTSP 주소 입력란에만 입력하세요.");
                return false;
            }
            try
            {
                address = RtspAddress.Edit(adding ? null : _selectedCamera,
                    (AddressEdit)AddressMode.SelectedIndex, RtspUrlBox.Password);
            }
            catch (ArgumentException ex)
            {
                MessageBox.Show(DatabaseService.SafeLog(ex.Message));
                return false;
            }
            if (!RecordingService.ValidAddress(address))
            {
                MessageBox.Show("호스트가 있는 RTSP 주소를 입력하세요.");
                return false;
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                MessageBox.Show("카메라 이름을 입력하세요.");
                return false;
            }

            if (group == null)
            {
                MessageBox.Show("설치 건물을 선택하세요.");
                return false;
            }

            return true;
        }

        // 카메라 등록
        private async void AddButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (Owner is MainWindow { IsShuttingDown: true }) return;
            if (!TryReadForm(
                out string cameraId,
                out string name,
                out CameraGroup? group, out string address, adding: true))
                return;

            // 중복 ID 확인
            bool duplicate = CameraItems.Any(c =>
                string.Equals(
                    c.CameraId,
                    cameraId,
                    StringComparison.OrdinalIgnoreCase));

            if (duplicate)
            {
                MessageBox.Show("이미 등록된 카메라 ID입니다.");
                return;
            }

            Camera camera = new Camera
            {
                CameraId = cameraId,
                Name = name,
                Building = group!.Name,
                GroupId = group.Id,
                IpAddress = IpAddressBox.Text.Trim(),
                RtspUrl = address
            };

            if (!IsVisible || Owner is MainWindow { IsShuttingDown: true }) return;
            IsEnabled = false;
            try
            {
                // 1. 데이터베이스에 먼저 저장
                await _databaseService.SaveCameraAsync(camera, allowUpdate: false);

                // 2. 저장 성공 후 메모리에도 반영
                group.Cameras.Add(camera);
                CameraItems.Add(camera);

                CameraGrid.SelectedItem = camera;

                // ?.는 이벤트에 구독자가 존재할 때만 Invoke()를 실행하도록 해줌
                /* 구독하는 방법은 다른 클래스에서 아래 코드 추가, += 이 구독한다는 의미, 현재 클래스의 인스턴스 생성이 필요한건 일반 property에 접근하는 방법과 똑같음
                 * window.LogGenerated += message =>
                 * {
                 *     AddLog("INFO", message);
                 * };
                 */
                LogGenerated?.Invoke(
                    $"카메라 등록: {camera.DisplayName}");

                MessageBox.Show("카메라가 등록되었습니다.");
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"카메라 등록 실패\n{ManagementError(ex)}");
            }
            finally
            {
                IsEnabled = true;
                if (Owner is MainWindow { IsShuttingDown: true }) Close();
            }
        }

        // 카메라 수정
        private async void UpdateButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (Owner is MainWindow { IsShuttingDown: true }) return;
            if (_selectedCamera == null)
            {
                MessageBox.Show("수정할 카메라를 선택하세요.");
                return;
            }

            if (!TryReadForm(
                out string cameraId,
                out string name,
                out CameraGroup? group, out string address, adding: false))
                return;

            bool duplicate = CameraItems.Any(c =>
                !ReferenceEquals(c, _selectedCamera) &&
                string.Equals(
                    c.CameraId,
                    cameraId,
                    StringComparison.OrdinalIgnoreCase));

            if (duplicate)
            {
                MessageBox.Show("이미 사용 중인 카메라 ID입니다.");
                return;
            }

            // 기존 데이터는 DB 저장 성공 전까지 변경하지 않음
            Camera updatedCamera = new Camera
            {
                CameraId = cameraId,
                Name = name,
                Building = group!.Name,
                GroupId = group.Id,
                IpAddress = IpAddressBox.Text.Trim(),
                RtspUrl = address
            };

            Camera selected = _selectedCamera;
            var mode = (AddressEdit)AddressMode.SelectedIndex;
            if ((mode is AddressEdit.RemoveCredentials or AddressEdit.ProtectLegacy || selected.AddressLocked) &&
                MessageBox.Show(this, selected.AddressLocked ? "복호화되지 않은 주소를 새 주소로 덮어쓰시겠습니까?" :
                    mode == AddressEdit.RemoveCredentials ? "주소에서 사용자 이름과 비밀번호를 삭제하시겠습니까?" :
                    "이 Windows 계정으로 주소를 보호하시겠습니까? 다른 사용자나 PC에서 연결이 중단될 수 있습니다.",
                    "RTSP 주소 변경", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                    != MessageBoxResult.Yes) return;

            string originalCameraId = selected.CameraId;
            bool addressChanged = selected.RtspUrl != updatedCamera.RtspUrl;
            if (originalCameraId != cameraId)
            {
                MessageBox.Show(this, "등록된 카메라 ID는 변경할 수 없습니다.");
                return;
            }

            if (!IsVisible || Owner is MainWindow { IsShuttingDown: true }) return;
            IsEnabled = false;
            try
            {
                if (addressChanged && !await PrepareChangeAsync(selected)) return;
                if (Owner is MainWindow { IsShuttingDown: true }) return;
                // 1. DB 데이터 수정
                await _databaseService.UpdateCameraAsync(
                    originalCameraId,
                    updatedCamera, selected.AddressVersion, mode == AddressEdit.Keep);

                // 2. 건물 그룹이 바뀌었다면 이동
                CameraGroup? oldGroup = CameraGroups.FirstOrDefault(
                    g => g.Cameras.Contains(selected));

                if (oldGroup != group)
                {
                    oldGroup?.Cameras.Remove(selected);
                    group.Cameras.Add(selected);
                }

                // 3. 메모리 데이터 갱신
                selected.GroupId = group.Id;
                selected.Name = updatedCamera.Name;
                selected.Building = updatedCamera.Building;
                selected.IpAddress = updatedCamera.IpAddress;
                selected.AddressLocked = false;
                selected.AddressVersion = updatedCamera.AddressVersion;
                if (mode != AddressEdit.Keep) selected.LegacyCredentials = false;
                selected.RtspUrl = updatedCamera.RtspUrl;
                ShowAddress(selected);

                CameraGrid.Items.Refresh();

                LogGenerated?.Invoke(
                    $"카메라 정보 수정: {selected.DisplayName}");

                MessageBox.Show("카메라 정보가 수정되었습니다.");
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"카메라 수정 실패 · 원본을 다시 조회하고 필요하면 주소를 재입력하세요.\n{ManagementError(ex)}");
            }
            finally
            {
                IsEnabled = true;
                if (Owner is MainWindow { IsShuttingDown: true }) Close();
            }
        }


        internal async Task<bool> PrepareChangeAsync(Camera camera)
        {
            if (_recordings?.HasSession(camera.CameraId) == true)
                throw new InvalidOperationException("녹화 종료 후 주소를 변경하거나 카메라를 삭제하세요.");
            return Owner is not MainWindow main || await main.PrepareCameraChangeAsync(camera);
        }

        // 카메라 삭제
        private async void DeleteButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            if (Owner is MainWindow { IsShuttingDown: true }) return;
            if (_selectedCamera == null)
            {
                MessageBox.Show("삭제할 카메라를 선택하세요.");
                return;
            }

            if (_recordings?.HasSession(_selectedCamera.CameraId) == true)
            {
                MessageBox.Show("녹화 종료 후 카메라를 삭제하세요.");
                return;
            }

            var result = MessageBox.Show(
                $"{_selectedCamera.DisplayName} 카메라를 삭제하시겠습니까?",
                "카메라 삭제",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result != MessageBoxResult.Yes)
                return;

            Camera camera = _selectedCamera;

            if (!IsVisible || Owner is MainWindow { IsShuttingDown: true }) return;
            IsEnabled = false;
            try
            {
                if (!await PrepareChangeAsync(camera) || Owner is MainWindow { IsShuttingDown: true }) return;
                await _databaseService.DeleteCameraAsync(camera.CameraId, camera.AddressVersion);

                // 2. 화면 데이터에서도 삭제
                CameraGroup? group = CameraGroups.FirstOrDefault(
                    g => g.Cameras.Contains(camera));

                group?.Cameras.Remove(camera);

                CameraItems.Remove(camera);

                _selectedCamera = null;

                ResetForm();

                LogGenerated?.Invoke(
                    $"카메라 삭제: {camera.DisplayName}");

                MessageBox.Show("카메라가 삭제되었습니다.");
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"카메라 삭제 실패\n{ManagementError(ex)}");
            }
            finally
            {
                IsEnabled = true;
                if (Owner is MainWindow { IsShuttingDown: true }) Close();
            }
        }


        // 입력 필드 초기화
        private void ResetForm()
        {
            CameraGrid.SelectedItem = null;

            _selectedCamera = null;
            CameraIdBox.IsReadOnly = false;
            AddCamera.IsEnabled = true;
            CameraIdBox.Clear();
            CameraNameBox.Clear();
            IpAddressBox.Clear();
            AddressMode.SelectedIndex = (int)AddressEdit.Replace;
            AddressStatus.Text = "등록 시 전체 주소 입력";
            RtspUrlBox.Clear();

            if (CameraGroups.Count > 0)
                BuildingComboBox.SelectedIndex = Math.Max(0, GroupList.SelectedIndex);
        }
    }
}
