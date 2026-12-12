using System.Text.Json;
using System.Net;
using System.IO;
using System.Windows;
using System.Windows.Media;

namespace Shared.Services;

public class ThemeService
{

    public void LoadTheme(string jsonPath)
    {
        if (!File.Exists(jsonPath)) return;

        try
        {
            // 1. 配置解析选项
            var options = new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip, // ✨ 关键：允许并跳过注释
                AllowTrailingCommas = true                  // ✨ 建议：允许最后一个属性后面有逗号
            };

            using (var stream = new FileStream(jsonPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(stream))
            {
                string jsonString = reader.ReadToEnd();

                // 2. 传入 options 进行解析
                using (JsonDocument doc = JsonDocument.Parse(jsonString, options))
                {
                    // 注意：你的 JSON 根节点是 "workbench.colorCustomizations"
                    if (doc.RootElement.TryGetProperty("workbench.colorCustomizations", out var colors))
                    {
                        foreach (var property in colors.EnumerateObject())
                        {
                            string key = property.Name;
                            string hexColor = property.Value.GetString();

                            if (!string.IsNullOrEmpty(hexColor))
                            {
                                try
                                {
                                    var color = (Color)ColorConverter.ConvertFromString(hexColor);
                                    var brush = new SolidColorBrush(color);
                                    brush.Freeze();
                                    Application.Current.Resources[key] = brush;
                                }
                                catch { /* 颜色格式非法则跳过 */ }
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"加载主题失败: {ex.Message}");
        }
    }
    private FileSystemWatcher _watcher;

    private DateTime _lastRead = DateTime.MinValue;

    public void WatchThemeFile(string path)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(path));
        string fileName = Path.GetFileName(path);

        _watcher = new FileSystemWatcher(directory, fileName);
        _watcher.NotifyFilter = NotifyFilters.LastWrite;

        _watcher.Changed += (s, e) =>
        {
            // 防抖：如果两次触发间隔小于 500 毫秒，忽略第二次
            if (DateTime.Now - _lastRead < TimeSpan.FromMilliseconds(500)) return;
            _lastRead = DateTime.Now;

            // 必须异步执行，因为文件可能还在被编辑器占用锁定
            Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                await Task.Delay(100); // 给编辑器一点释放文件锁的时间
                LoadTheme(path);
            }, System.Windows.Threading.DispatcherPriority.Background);
        };

        _watcher.EnableRaisingEvents = true;
    }


}
