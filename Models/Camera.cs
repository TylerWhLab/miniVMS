
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace VideoMonitor.Models
{
    public class Camera : INotifyPropertyChanged // property가 변경되면 wpf에 통지하여 새로운 값이 출력되도록 데이터 바인딩할 수 있음
    {
        private string _cameraId = "";
        private string _name = "";
        private string _building = "";
        private string _ipAddress = "";
        private string _rtspUrl = "";

        public string CameraId
        {
            get => _cameraId;
            set => SetField(ref _cameraId, value);
        }

        public string Name
        {
            get => _name;
            set => SetField(ref _name, value);
        }

        public string Building
        {
            get => _building;
            set => SetField(ref _building, value);
        }

        public string IpAddress
        {
            get => _ipAddress;
            set => SetField(ref _ipAddress, value);
        }

        internal long GroupId { get; set; }

        private bool? _recording = false;
        public bool? Recording
        {
            get => _recording;
            internal set
            {
                if (SetField(ref _recording, value))
                    PropertyChanged?.Invoke(this, new(nameof(RecordingLabel)));
            }
        }
        public string RecordingLabel => Recording switch { true => "REC: ON", false => "REC: OFF", _ => "REC: 확인 중" };

        internal bool AddressLocked { get; set; }
        internal bool LegacyCredentials { get; set; }
        internal DateTime? AddressVersion { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public string RtspUrl
        {
            get => _rtspUrl;
            set => SetField(ref _rtspUrl, value);
        }

        private CameraHealthResult? _health;
        public CameraHealthResult? Health
        {
            get => _health;
            internal set => SetField(ref _health, value);
        }

        private CameraReconnectState? _reconnect;
        public CameraReconnectState? Reconnect
        {
            get => _reconnect;
            internal set => SetField(ref _reconnect, value);
        }

        // TreeView에 표시할 이름
        public string DisplayName => DiagnosticText.Redact($"{CameraId} | {Name}");

        public event PropertyChangedEventHandler? PropertyChanged;

        protected bool SetField<T>(
            ref T field,
            T value,
            [CallerMemberName] string? propertyName = null)
        {
            if (Equals(field, value))
                return false;

            field = value;

            PropertyChanged?.Invoke(
                this,
                new PropertyChangedEventArgs(propertyName));

            // ID 또는 이름이 바뀌면 표시 이름도 갱신
            if (propertyName == nameof(CameraId) ||
                propertyName == nameof(Name))
            {
                PropertyChanged?.Invoke(
                    this,
                    new PropertyChangedEventArgs(nameof(DisplayName)));
            }

            return true;
        }
    }
}
