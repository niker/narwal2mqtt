namespace NarwalServer.Services;

// ---- wire-aligned enums (numbers are protobuf values) ----

public enum FanLevel { Unspecified = 0, Mute = 1, Normal = 2, Strong = 3, Deep = 4, Super = 5 }
public enum MopHumidity { Unspecified = 0, Dry = 1, Normal = 2, Wet = 3 }

/// <summary>CleanMode protobuf wire values: 1 SMART 2 SWEEP 3 MOP 4 SYNC 5 SWEEP_THEN_MOP.</summary>
public enum CleanMode { Unspecified = 0, Smart = 1, Sweep = 2, Mop = 3, Sync = 4, SweepThenMop = 5 }

/// <summary>RobotTaskStatus_TaskType wire values.</summary>
public enum TaskType
{
    Unspecified = 0, Idle = 1, Sweep = 2, Mop = 3, SweepThenMop = 4, SweepAndMop = 5,
    SmartClean = 6, BuildMap = 7, Parking = 8, Departure = 9, Recall = 10, NetConfig = 11,
    Upgrade = 12, Relocalization = 13, WashAndDryMop = 14, Pairing = 15, UpdateMap = 16,
    CompositeClean = 17, DustGathering = 19, DryStationBag = 20, Telecontrol = 21,
    MaintainFloor = 22, SearchPerson = 23, VideoCruise = 24, SearchPet = 27, WaitingCommand = 28,
}

public enum StationContact { Unspecified = 0, NotContacted = 1, Contacted = 2, Charging = 3 }
public enum ChargingStatus { Unspecified = 0, Charging = 1, Discharging = 2, NotCharging = 3, Full = 4, BatteryProtection = 5 }

// ---- DTOs ----

public record DeviceDto(
    string DeviceId, string Name, string ProductId, string? ProductModel,
    string? FirmwareVersion, string? Sn);

public record ErrorDto(int Code, int Level, string? Detail);

public record RoomCleanedTimesDto(int RoomId, int Sweep, int Mop, int Sync, int Second);

public class DeviceStateDto
{
    public string DeviceId { get; set; } = "";
    public float Battery { get; set; }
    public TaskType Task { get; set; }
    public bool Paused { get; set; }
    public bool TanksAttention { get; set; }
    public StationContact StationContact { get; set; }
    public ChargingStatus Charging { get; set; }
    public FanLevel? FanLevel { get; set; }
    public MopHumidity? MopHumidity { get; set; }
    public uint MapId { get; set; }
    public int DustBoxState { get; set; }
    public int DustBagState { get; set; }
    public int CleanWaterTank { get; set; }
    public int SewageTank { get; set; }
    public int DetergentState { get; set; }
    public int StationBagStatus { get; set; }
    public int RobotWaterTank { get; set; }
    public int HeavyDetergentRemainPercent { get; set; } = -1;
    public bool HasStation { get; set; }
    public List<ErrorDto> Errors { get; set; } = [];
    public WorkingDto? Working { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; }
    public bool Online { get; set; }
}

public class WorkingDto
{
    public float Progress { get; set; }
    public float CoveredAreaM2 { get; set; }
    public ulong TimeConsumingS { get; set; }
    public ulong RemainedTimeS { get; set; }
    public long CleaningZoneId { get; set; } = -1;
    public List<RoomCleanedTimesDto> RoomTimes { get; set; } = [];
    public DateTimeOffset UpdatedUtc { get; set; }
}

public record PoseDto(float X, float Y, float Theta);
public record PathPt(float X, float Y);
public record RoomDto(int Id, string Name, uint Color, int TypeId);
public record BorderDto(int Bottom, int Top, int Left, int Right);

public class MapDto
{
    public uint MapId { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int ResolutionMm { get; set; }
    public BorderDto? Border { get; set; }
    public PoseDto? Station { get; set; }
    public PoseDto? RobotPose { get; set; }
    public List<RoomDto> Rooms { get; set; } = [];
    public int RotateAngle { get; set; }
    public bool IsMainMap { get; set; }
    /// <summary>base64 of the full stripped GetMap_Response body (for the 3d-map.js engine later).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string RawB64 { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore] public PoseDto? Origin { get; set; }   // StaticMapPayload f7: map frame pose in world frame

    /// <summary>Cleaned-path trajectory points (StaticMapPayload f13), world meters.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<PathPt> Trajectory { get; set; } = [];

    /// <summary>Raw zlib grid blob (StaticMapPayload f17) — decoded by MapGridDecoder for PNG rendering.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public byte[]? GridZlib { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public int GridFormat { get; set; }
    public DateTimeOffset FetchedUtc { get; set; }
}

public class StartCleanRequestDto
{
    /// <summary>Smart|Sweep|Mop|Sync|SweepThenMop (wire 1..5).</summary>
    public CleanMode Mode { get; set; } = CleanMode.Smart;
    /// <summary>true = whole map.</summary>
    public bool Whole { get; set; }
    /// <summary>ordered room ids (used when Whole=false).</summary>
    public List<int> Rooms { get; set; } = [];
    public FanLevel FanLevel { get; set; } = FanLevel.Normal;
    public MopHumidity MopHumidity { get; set; } = MopHumidity.Normal;
    /// <summary>passes/times count, default 1.</summary>
    public int Times { get; set; } = 1;
}

public enum QuickProfile
{
    /// <summary>App "quick clean" — easy_clean/start with empty body (robot decides).</summary>
    QuickClean = 0,
    Vacuum = 1,
    Mop = 2,
    Sync = 3,
    SweepThenMop = 4,
}

public record CommandResult(bool Ok, string? Error = null);
