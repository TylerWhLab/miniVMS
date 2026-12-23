
using System.Collections.ObjectModel;
using System.ComponentModel;

namespace VideoMonitor.Models
{
    public class CameraGroup : INotifyPropertyChanged // 카메라를 건물별로 관리하기 위한 클래스
    {
        public long Id { get; internal set; }
        internal string Version { get; set; } = "";
        public string Name { get; private set; }
        public event PropertyChangedEventHandler? PropertyChanged;

        internal void Rename(string name, string version)
        {
            Name = name;
            Version = version;
            foreach (var camera in Cameras) camera.Building = name;
            PropertyChanged?.Invoke(this, new(nameof(Name)));
        }

        public ObservableCollection<Camera> Cameras { get; }
            = new ObservableCollection<Camera>();

        public CameraGroup(string name)
        {
            Name = name;
        }
    }
}


/*
 그룹을 분리하면 카메라가 많아져도 관리하기 용이
 CameraGroup
│
├── 건물 A
│   ├── CAM-01 | 정문
│   └── CAM-02 | 후문
│
└── 건물 B
    ├── CAM-03 | 주차장
    └── CAM-04 | 로비
 */
