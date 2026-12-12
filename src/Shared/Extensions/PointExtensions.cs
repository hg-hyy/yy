using System;
using System.Collections.Generic;
using System.Text;

namespace Shared.Extensions;

public static class PointExtensions
{
    // 将 Core 模型转为 WPF 坐标
    public static System.Windows.Point ToWpf(this Core.Models.CorePoint p)
        => new System.Windows.Point(p.X, p.Y);

    // 将 WPF 坐标转回 Core 模型
    public static Core.Models.CorePoint ToCore(this System.Windows.Point p)
        => new Core.Models.CorePoint(p.X, p.Y);
}
