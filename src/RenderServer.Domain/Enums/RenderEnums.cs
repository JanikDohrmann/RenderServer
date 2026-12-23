namespace RenderServer.Domain.Enums;

public enum RenderJobStatus
{
    Draft = 0,
    Uploading = 1,
    Validating = 2,
    Queued = 3,
    Running = 4,
    Cancelling = 5,
    Cancelled = 6,
    Failed = 7,
    Completed = 8
}

public enum RenderTaskStatus
{
    Queued = 0,
    Running = 1,
    Completed = 2,
    Failed = 3,
    Cancelled = 4
}

public enum RenderAttemptStatus
{
    Running = 0,
    Completed = 1,
    Failed = 2,
    Cancelled = 3,
    Interrupted = 4
}

public enum ComputeDevicePreference
{
    Auto = 0,
    Gpu = 1,
    Optix = 2,
    Cuda = 3,
    Hip = 4,
    OneApi = 5,
    Cpu = 6
}

public enum RenderOutputFormat
{
    Png = 0,
    OpenExr = 1
}

public enum ScenePackageType
{
    None = 0,
    SingleBlend = 1,
    ZipArchive = 2
}

public enum ArtifactPreviewStatus
{
    Pending = 0,
    Available = 1,
    Failed = 2,
    NotApplicable = 3
}

public enum ArtifactIntegrityStatus
{
    Valid = 0,
    QuarantinePending = 1,
    Quarantined = 2,
    Missing = 3,
    Corrupted = 4,
    Unverified = 5
}

public enum NodeConnectivity
{
    Online = 0,
    Offline = 1
}

public enum NodeSchedulingMode
{
    Enabled = 0,
    Draining = 1,
    Disabled = 2
}

public enum ScheduleCutoffPolicy
{
    SoftStop = 0,
    HardStop = 1
}

public enum BlenderVersionMatchPolicy
{
    Exact = 0,
    AllowPatchDifference = 1
}

public enum BackendConsistencyPolicy
{
    StrictSameBackend = 0,
    AllowPerNodeBackend = 1
}
