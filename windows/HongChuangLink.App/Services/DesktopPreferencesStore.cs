using System.Text.Json;
using HongChuangLink.Core;

namespace HongChuangLink.App.Services;

/// <summary>
/// 桌面端交互偏好快照。
/// </summary>
public sealed record DesktopPreferencesSnapshot(
    bool MinimizeToTrayEnabled = true,
    bool CloseHintShown = false);

/// <summary>
/// 持久化桌面端托盘与关闭行为偏好（JSON 原子写入，缺失或损坏时安全回退默认值）。
/// 与 <see cref="DiagnosticsHostService.DefaultStateDirectory"/> 共用同一本地状态目录。
/// </summary>
public sealed class DesktopPreferencesStore
{
    public const string FileName = "desktop-preferences.json";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly object _gate = new();
    private readonly string _directory;
    private readonly string _filePath;
    private DesktopPreferencesSnapshot _current;

    public DesktopPreferencesStore()
        : this(DiagnosticsHostService.DefaultStateDirectory())
    {
    }

    public DesktopPreferencesStore(string stateDirectory)
    {
        if (string.IsNullOrWhiteSpace(stateDirectory))
        {
            throw new ArgumentException("状态目录不能为空。", nameof(stateDirectory));
        }

        _directory = Path.GetFullPath(stateDirectory);
        _filePath = Path.Combine(_directory, FileName);
        _current = ReadFromDisk();
    }

    public string FilePath => _filePath;

    public DesktopPreferencesSnapshot Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public bool MinimizeToTrayEnabled
    {
        get
        {
            lock (_gate)
            {
                return _current.MinimizeToTrayEnabled;
            }
        }
    }

    public bool CloseHintShown
    {
        get
        {
            lock (_gate)
            {
                return _current.CloseHintShown;
            }
        }
    }

    /// <summary>
    /// 从磁盘重新加载偏好设置；文件不存在或内容损坏时返回默认值且不抛出异常。
    /// </summary>
    public DesktopPreferencesSnapshot Load()
    {
        lock (_gate)
        {
            _current = ReadFromDisk();
            return _current;
        }
    }

    /// <summary>
    /// 通过临时文件写穿并原子替换的方式保存偏好快照。
    /// </summary>
    public bool TrySave(DesktopPreferencesSnapshot snapshot, out string? errorMessage)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(_directory);
                var payload = JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions);
                StateFile.WriteAtomically(_filePath, payload);
                _current = snapshot;
                errorMessage = null;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                errorMessage = $"无法保存桌面偏好设置：{ex.Message}";
                return false;
            }
        }
    }

    /// <summary>
    /// 更新关闭主窗口时是否最小化到系统托盘。
    /// </summary>
    public bool TrySetMinimizeToTrayEnabled(bool enabled, out string? errorMessage)
    {
        lock (_gate)
        {
            return TrySave(_current with { MinimizeToTrayEnabled = enabled }, out errorMessage);
        }
    }

    /// <summary>
    /// 标记已展示过首次关闭至系统托盘的提示。
    /// </summary>
    public bool TryMarkCloseHintShown(out string? errorMessage)
    {
        lock (_gate)
        {
            if (_current.CloseHintShown)
            {
                errorMessage = null;
                return true;
            }

            return TrySave(_current with { CloseHintShown = true }, out errorMessage);
        }
    }

    private DesktopPreferencesSnapshot ReadFromDisk()
    {
        if (!File.Exists(_filePath))
        {
            return new DesktopPreferencesSnapshot();
        }

        try
        {
            var raw = File.ReadAllBytes(_filePath);
            var parsed = JsonSerializer.Deserialize<StoredDesktopPreferences>(raw, JsonOptions);
            if (parsed is null)
            {
                return new DesktopPreferencesSnapshot();
            }

            return new DesktopPreferencesSnapshot(
                MinimizeToTrayEnabled: parsed.MinimizeToTrayEnabled,
                CloseHintShown: parsed.CloseHintShown);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return new DesktopPreferencesSnapshot();
        }
    }

    private sealed class StoredDesktopPreferences
    {
        // 显式保留默认值，确保旧版或局部 JSON 缺少字段时仍安全回退。
        public bool MinimizeToTrayEnabled { get; set; } = true;
        public bool CloseHintShown { get; set; }
    }
}
