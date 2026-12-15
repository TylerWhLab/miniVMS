
using System.Collections.ObjectModel;

namespace VideoMonitor.Models
{
    public class CameraGroup // 카메라를 건물별로 관리하기 위한 클래스
    {
        public string Name { get; set; }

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