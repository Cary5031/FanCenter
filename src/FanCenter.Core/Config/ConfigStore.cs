using System.Text.Json;

namespace FanCenter.Core.Config;

/// <summary>設定檔讀寫（%AppData%\FanCenter\config.json），以暫存檔＋取代的方式原子寫入。</summary>
public sealed class ConfigStore
{
    private readonly object _gate = new();

    public ConfigStore(string directory)
    {
        Directory = directory;
        System.IO.Directory.CreateDirectory(directory);
    }

    public string Directory { get; }

    public string ConfigPath => Path.Combine(Directory, "config.json");

    public string ModelsPath => Path.Combine(Directory, "models.json");

    public string RecoveryPath => Path.Combine(Directory, "recovery.json");

    /// <summary>顯示卡各路供電接頭的電阻基準（學習中的累積量與學到的基準）。</summary>
    public string PowerRailsPath => Path.Combine(Directory, "power-rails.json");

    /// <summary>UPS 記錄到的停電、電壓異常與過載。</summary>
    public string UpsEventsPath => Path.Combine(Directory, "ups-events.json");

    public string LogDirectory => Path.Combine(Directory, "logs");

    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FanCenter");

    public AppConfig Load()
    {
        lock (_gate)
        {
            try
            {
                if (File.Exists(ConfigPath))
                {
                    var config = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigPath), AppConfig.JsonOptions);
                    if (config is not null)
                    {
                        return config;
                    }
                }
            }
            catch (JsonException)
            {
                // 損毀：備份後使用預設值
                TryBackup();
            }

            return new AppConfig();
        }
    }

    public void Save(AppConfig config)
    {
        lock (_gate)
        {
            var json = JsonSerializer.Serialize(config, AppConfig.JsonOptions);
            var tmp = ConfigPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, ConfigPath, overwrite: true);
        }
    }

    private void TryBackup()
    {
        try
        {
            File.Copy(ConfigPath, ConfigPath + ".corrupt", overwrite: true);
        }
        catch (IOException)
        {
        }
    }
}
