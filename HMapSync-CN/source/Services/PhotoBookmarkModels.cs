using System;
using System.Collections.Generic;

namespace HMSync;

// 拍照收藏夹的数据模型。纯 DTO，不依赖 Dalamud / Lumina，HMSyncConfig 和测试项目都直接复用本文件。

/// <summary>一个拍照场景收藏：场景定位 + 机位 + 天气时间 + 氛围 + 机关图层，每组都有独立的“载入时是否还原”开关。</summary>
public sealed class PhotoBookmark
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = "";
    public string Tag { get; set; } = "默认收藏";
    public string Note { get; set; } = "";
    public bool Pinned { get; set; }
    public long CreatedAtUnix { get; set; }
    public long UpdatedAtUnix { get; set; }

    // 场景定位
    public uint TerritoryId { get; set; }
    public string? StageBg { get; set; }          // 过场舞台 Key（bg 或 bg#row）；null 表示普通地图
    public uint DressingRow { get; set; }         // 过场布景行号
    public uint LayoutKey { get; set; }           // 布局版本键（0 = 默认）
    public string ZoneDisplayName { get; set; } = "";

    // 机位
    public bool ApplyPosition { get; set; } = true;
    public float[]? Position { get; set; }        // [X, Y, Z, Facing]

    // 天气与时间
    public bool ApplyWeather { get; set; } = true;
    public byte WeatherId { get; set; }
    public uint WeatherDonor { get; set; }
    public bool WeatherNative { get; set; }       // true = 原生写入，false = 按预设/嫁接路由
    public bool ApplyTime { get; set; } = true;
    public bool TimeFrozen { get; set; }
    public ushort EorzeaHour { get; set; } = 12;
    public byte EorzeaMinute { get; set; }

    // 音乐与氛围
    public bool ApplyAtmosphere { get; set; }
    public uint BgmId { get; set; }               // 0 = 不改，1 = 静音，>1 = 指定曲目
    public bool StageLightsOut { get; set; }
    public bool HideVfx { get; set; }
    public bool RemoveNpcs { get; set; }
    public bool HideQuestSigns { get; set; }

    // 机关与图层
    public bool ApplyMapEffects { get; set; }
    public List<MapPhaseEffect> Effects { get; set; } = new();
    public List<MapPhaseFestival> Festivals { get; set; } = new();
    public List<uint> HiddenLayers { get; set; } = new();
    public List<ushort> ShownSlotObjects { get; set; } = new();
}

/// <summary>UI 发起“收藏当前场景”时的参数：用户填写的别名/标签/备注、要保存的内容组，以及 UI 侧维护的隐藏图层。</summary>
public sealed class PhotoBookmarkCaptureRequest
{
    public string Name { get; set; } = "";
    public string Tag { get; set; } = "默认收藏";
    public string Note { get; set; } = "";
    public bool ApplyPosition { get; set; } = true;
    public bool ApplyWeatherTime { get; set; } = true;
    public bool ApplyAtmosphere { get; set; }
    public bool ApplyMapEffects { get; set; }
    public List<uint> HiddenLayers { get; set; } = new();
}

/// <summary>机关槽位 → 状态（阶段预设与拍照收藏共用）。</summary>
public class MapPhaseEffect
{
    public ushort Slot { get; set; }
    public ushort State { get; set; }
}

/// <summary>节日装饰 → 阶段（阶段预设与拍照收藏共用）。</summary>
public class MapPhaseFestival
{
    public ushort Id { get; set; }
    public ushort Phase { get; set; }
}
