using Agent.Tools;
using Core.Interfaces;
using Microsoft.Agents.AI;

namespace Agent.Providers;

/// <summary>
/// 按需注入"当前用户"身份（姓名 / 站点地址）。
///
/// ★ 2026-10-31：**取消指纹去重**。
///   旧注释写的是"用户信息是静态的，session 内注入一次即可"，但 Instructions
///   不进对话历史 —— 一次之后就没了。静态 ≠ 可以只给一次，静态的意思恰恰是
///   "每次都给也不会变、也就不会有前后矛盾"，代价只有十来个 token。
/// </summary>
public sealed class UserContextProvider : OnDemandContextProvider
{
    private readonly IStorageService _storage;
    public UserContextProvider(IStorageService storage) => _storage = storage;

    protected override string[][] TriggerGroups => IntentLexicon.Groups(IntentLexicon.CtxUser);

    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
    {
        if (!IsTriggered(ExtractUserText(context)))
            return ValueTask.FromResult(new AIContext());

        var user = _storage.ConfigModel.UserConfig;

        return ValueTask.FromResult(new AIContext
        {
            Instructions = $"[用户] 姓名:{user.Username} 地址:{user.Url}"
        });
    }

    protected override ValueTask StoreAIContextAsync(
        InvokedContext context, CancellationToken ct = default)
        => ValueTask.CompletedTask;
}
