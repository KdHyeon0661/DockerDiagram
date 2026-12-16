namespace DockerDiagram.Models
{
    /// <summary>
    /// 도화지(시트) 위에 배치되는 개별 노드(아이템)의 종류를 정의합니다.
    /// </summary>
    public enum NodeType
    {
        Container,  // 실행 중인 도커 컨테이너
        Volume,     // 데이터를 저장하는 도커 볼륨 (보통 원통형 아이콘으로 표현)
        Internet,   // 외부 네트워크와의 연결을 나타내는 가상 노드
        HostPath    // Bind mount가 참조하는 Docker 호스트의 파일/폴더 경로
    }

    /// <summary>
    /// 여러 노드를 감싸는 그룹(박스)의 논리적, 시각적 종류를 정의합니다.
    /// </summary>
    public enum GroupType
    {
        General,    // 단순히 시각적으로 묶어두기 위한 일반 폴더/그룹
        Network     // 동일한 도커 네트워크(브릿지 등)에 속해 있음을 나타내는 네트워크 그룹
    }

    /// <summary>
    /// 다이어그램에서 노드와 노드를 연결하는 선(Connector)의 관계 종류를 정의합니다.
    /// </summary>
    public enum RelationType
    {
        Dependency,     // 컨테이너 간의 실행 순서/의존성 (Container <-> Container)
        VolumeMount,    // 컨테이너에 데이터를 저장하기 위한 마운트 (Container <-> Volume)
        NetworkAttach,  // 컨테이너가 외부 통신을 하기 위한 연결 (Container <-> Internet)
        SwarmPublishedPort,   // External Traffic -> Service 공개 포트
        SwarmSecretReference, // Service -> Secret 참조
        SwarmConfigReference, // Service -> Config 참조
        KubernetesOwner,     // Kubernetes ownerReferences 기반 관계 (Deployment/ReplicaSet/Pod 등)
        KubernetesSelector,  // Service selector가 Pod label을 선택하는 관계
        KubernetesVolumeClaim, // 워크로드가 PersistentVolumeClaim을 사용하는 관계
        KubernetesConfigReference,
        KubernetesSecretReference,
        DiagramFlow,
        ContainerToGroup,
        GroupVolumeMount
    }

    /// <summary>
    /// 프로그램이 도커 엔진에 접속하는 방식(엔드포인트)을 정의합니다.
    /// </summary>
    public enum EndpointType
    {
        Local,          // 내 PC의 로컬 도커 프로세스
        SshRemote,      // SSH 터널링을 통해 연결된 원격 서버의 도커
        DockerContext,  // Docker CLI context의 Docker endpoint로 직접 연결
        Kubernetes      // (미래 확장용) 쿠버네티스 API 서버 연결
    }

    /// <summary>
    /// 하나의 Workspace 또는 Sheet가 어떤 런타임 리소스 모델을 바라보는지 정의합니다.
    /// </summary>
    public enum RuntimeKind
    {
        DockerEngine,
        DockerSwarm,
        Kubernetes
    }

    /// <summary>
    /// 캔버스 요소가 표현하는 런타임 리소스의 의미입니다.
    /// 시각 타입(NodeType/GroupType)과 분리해 같은 카드 모양으로 Service, Secret, Config를 표현할 수 있습니다.
    /// </summary>
    public enum RuntimeResourceKind
    {
        Unspecified,
        DockerContainer,
        DockerVolume,
        ExternalTraffic,
        DockerNetwork,
        VisualGroup,
        SwarmService,
        SwarmVolume,
        SwarmExternalTraffic,
        SwarmOverlayNetwork,
        SwarmSecret,
        SwarmConfig,
        SwarmVisualGroup,
        HostPathReference
    }

    public enum RuntimeBindingState
    {
        Bound,
        Draft,
        Applying,
        Missing,
        Error
    }
}
