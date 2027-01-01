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
    public const string StartTest = "startTest";
    public const string StopTest = "stopTest";
    public const string GetTest = "getTest";
    /// <summary>Вернуть заводские лимиты и частоту CPU для режима.</summary>
    public const string FactoryCpu = "factoryCpu";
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
    /// <summary>Лимиты мощности можно менять на ходу (запуск с --no-lock, и регистр не заблокирован).</summary>
    public bool LimitsAdjustable { get; set; }
}

/// <summary>Какие датчики нужны: каждый лишний — это вызов прошивки. Температура CPU бесплатна и отдаётся всегда.</summary>
public sealed class SensorsRequestDto
{
    public bool GpuTemp { get; set; } = true;
    public bool Fans { get; set; } = true;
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

public static class TestKind
{
    public const string SelfTest = "selftest";
    public const string Tune = "tune";
    public const string CoreMap = "coremap";
}

public static class TestStatus
{
    public const string Idle = "idle";
    public const string Running = "running";
    public const string Done = "done";
    public const string Cancelled = "cancelled";
    public const string Failed = "failed";
}

public static class TestLevel
{
    public const string Ok = "ok";
    public const string Info = "info";
    public const string Warn = "warn";
    public const string Bad = "bad";
}

public sealed class TestFinding
{
    public string Level { get; set; } = TestLevel.Info;
    public string Text { get; set; } = "";
}

/// <summary>P-ядро или кластер из четырёх E-ядер на карте.</summary>
public sealed class CoreDto
{
    public string Name { get; set; } = "";
    public bool IsPCore { get; set; }
    /// <summary>Место внутри своего блока: столбец от Uncore к iGPU и ряд (какой из рядов верхний — неизвестно).</summary>
    public int Column { get; set; }
    public int Row { get; set; }
    /// <summary>Нагрев при работе в одиночку сверх остального кристалла, °C.</summary>
    public double Rise { get; set; }
    /// <summary>Во сколько раз этот нагрев больше, чем у типичного ядра того же вида.</summary>
    public double Ratio { get; set; } = 1;
    public int LoadTemp { get; set; }
    public string Level { get; set; } = TestLevel.Ok;
}

public sealed class TestRequestDto
{
    public string Kind { get; set; } = "";
}

/// <summary>Ход и результат теста: самотеста, автоподстройки или карты ядер.</summary>
public sealed class TestDto
{
    public string Kind { get; set; } = "";
    public string Status { get; set; } = TestStatus.Idle;
    public string Stage { get; set; } = "";
    /// <summary>0..100</summary>
    public int Progress { get; set; }
    public double Watts { get; set; }
    public int Temp { get; set; }
    public int? FanRpm { get; set; }

    /// <summary>Общая оценка — худшая из находок.</summary>
    public string Level { get; set; } = TestLevel.Info;
    public string Title { get; set; } = "";
    public List<TestFinding> Findings { get; set; } = new();
    public List<CoreDto> Cores { get; set; } = new();
    public string ReportPath { get; set; } = "";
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
