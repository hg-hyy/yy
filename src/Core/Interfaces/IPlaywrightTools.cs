using System;
using System.Threading;
using System.Threading.Tasks;

namespace Core.Interfaces;

public interface IPlaywrightTools
{
    // 注入运行时产生的 Page 对象
    void SetPage(object pageInstance);

    /// <summary>
    /// 惰性页面来源（2026-12-06）。为 <c>null</c> 时行为与旧实现逐字一致。
    ///
    /// <para><b>为什么需要它</b>：<see cref="SetPage"/> 是"推"模式——只有执行链
    /// （<c>TestRunViewModel</c> / <c>run-sut-suite</c>）在用例开始前把页推进来。
    /// 聊天模式没有任何人推页，于是 Playwright 工具一被调用就是
    /// <c>NullReferenceException</c>（实测：<c>[导航失败]: Object reference not set to an
    /// instance of an object.</c>，模型只能得出"引擎坏了"的错误结论）。</para>
    ///
    /// <para>这里给一个"拉"模式的入口：工具在真正动手前，如果手上没有可用页，
    /// 就向提供方要一次。用 <c>object</c> 而不是 <c>IPage</c>：本接口所在的 Core
    /// 不引用 Microsoft.Playwright，实现侧自行转换。</para>
    /// </summary>
    Func<CancellationToken, Task<(object? Page, string? Error)>>? PageProvider { get; set; }
}
