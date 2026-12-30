using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PredatorGuard.Shared;

public static class IpcNames
{
    public const string PipeName = "PredatorGuard.Ipc";
}

public static class IpcJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

public static class IpcCommands
{
    public const string Ping = "ping";
    public const string GetState = "getState";
    public const string GetSettings = "getSettings";
    public const string SaveSettings = "saveSettings";
    public const string SetProfile = "setProfile";
    public const string GetSensors = "getSensors";
    public const string PreviewLighting = "previewLighting";
    public const string SetWidgetPosition = "setWidgetPosition";
    public const string KeyZone = "keyZone";
    public const string GetAnimations = "getAnimations";
}

public static class IpcEvents
{
    public const string ProfileChanged = "profileChanged";
    public const string SettingsChanged = "settingsChanged";
    public const string AnimationState = "animationState";
}

/// <summary>Одна строка JSON = одно сообщение.</summary>
public sealed class IpcRequest
{
    public int Id { get; set; }
    public string Cmd { get; set; } = "";
    public JsonElement? Data { get; set; }
}

/// <summary>Ответ на запрос (Id &gt; 0) или событие от демона (Event != null).</summary>
public sealed class IpcMessage
{
    public int Id { get; set; }
    public string? Event { get; set; }
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public JsonElement? Data { get; set; }
}

public sealed class StateDto
{
    public string Version { get; set; } = "";
    public string Profile { get; set; } = "";
    /// <summary>Ac, Battery, Unknown</summary>
    public string PowerSource { get; set; } = "Unknown";
    /// <summary>Запущена анимация, которой нужны события клавиш (агент тогда присылает зоны нажатий).</summary>
    public bool AnimationNeedsKeys { get; set; }
}

public sealed class SensorsDto
{
    public int? CpuTemp { get; set; }
    public int? GpuTemp { get; set; }
    public int? CpuFanRpm { get; set; }
    public int? GpuFanRpm { get; set; }
}

public sealed class WidgetPositionDto
{
    public double Left { get; set; }
    public double Top { get; set; }
}

public sealed class KeyZoneDto
{
    /// <summary>Зона клавиатуры 0..3 (слева направо), в которой нажата клавиша.</summary>
    public int Zone { get; set; }
}

public sealed class AnimationStateDto
{
    public bool NeedsKeys { get; set; }
}

public sealed class AnimationInfoDto
{
    public string Name { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public Dictionary<string, string> Parameters { get; set; } = new();
}

public sealed class SetProfileDto
{
    public string Profile { get; set; } = "";
}

public sealed class ProfileChangedDto
{
    public string Profile { get; set; } = "";
    /// <summary>key, ac, battery, ui, startup</summary>
    public string Source { get; set; } = "";
    public string PowerSource { get; set; } = "Unknown";
    public List<string> Lines { get; set; } = new();
}
