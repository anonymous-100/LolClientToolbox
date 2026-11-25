using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using LolClientToolbox.Contracts;

namespace LolClientToolbox.Plugins;

/// <summary>
/// 插件私有设置：plugins/&lt;id&gt;/settings.json。
/// 用 JsonElement 存值，Get&lt;T&gt; 时再反序列化 —— 插件存什么类型自己说了算，
/// 存错了类型也不会崩，退回 fallback。
///
/// 热插拔相关：重载插件时这个文件原样保留，WasFresh=false，
/// 所以插件不会误以为自己是「第一次运行」而重复做迁移。
/// </summary>
internal sealed class PluginSettingsStore : IPluginSettings
{
    private readonly string _path;
    private readonly List<SettingSchema> _schema;
    private readonly object _gate = new();
    private Dictionary<string, JsonElement> _vals = new(StringComparer.Ordinal);

    /// <summary>本次启动时 settings.json 是否本来不存在（插件用它做一次性迁移）。</summary>
    public bool WasFresh { get; }

    public PluginSettingsStore(string path, List<SettingSchema> schema)
    {
        _path = path;
        _schema = schema;
        bool existed = File.Exists(_path);
        WasFresh = !existed;
        bool broken = false;
        if (existed)
        {
            try
            {
                _vals = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(_path))
                        ?? new(StringComparer.Ordinal);
            }
            catch
            {
                // 文件坏了：先留一份 .bad 备份再按默认值重建。
                // 直接覆盖等于把用户原来的设置悄悄删了（2026-11-25 审查发现）。
                broken = true;
                try { File.Copy(_path, _path + ".bad", overwrite: true); } catch { }
            }
        }
        // 缺键补默认值（不覆盖用户已存的值）
        bool dirty = broken;
        foreach (var s in _schema)
        {
            if (s.Default is null) continue;
            if (!_vals.ContainsKey(s.Key)) { _vals[s.Key] = s.Default.Value; dirty = true; }
        }
        if (dirty) Save();
    }

    public T Get<T>(string key, T fallback)
    {
        JsonElement e;
        lock (_gate)
        {
            if (!_vals.TryGetValue(key, out e)) return fallback;
        }
        try
        {
            var v = e.Deserialize<T>();
            if (v is not null) return v;
        }
        catch { /* 类型不匹配就退回 fallback */ }
        return fallback;
    }

    public void Set<T>(string key, T value)
    {
        var el = JsonSerializer.SerializeToElement(value);
        lock (_gate) _vals[key] = el;
    }

    public void Save()
    {
        string json;
        lock (_gate)
        {
            json = JsonSerializer.Serialize(_vals, new JsonSerializerOptions { WriteIndented = true });
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, json);
        }
        catch { /* 写不进去不影响使用 */ }
    }
}
