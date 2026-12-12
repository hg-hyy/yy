using Agent.Services;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Agent.Memory;

public class UserInfo
{
    public string? UserName { get; set; }
    public int? UserAge { get; set; }
}


public class UserInfoMemory : AIContextProvider
{
    private readonly ProviderSessionState<UserInfo> _sessionState;
    private IReadOnlyList<string>? _stateKeys;
    private readonly IChatClient _chatClient;

    // ── 持久化路径
    private static readonly string _persistPath = Path.Combine(
        AgentService.AppDataRoot, "userinfo-memory.json");

    public UserInfoMemory(IChatClient chatClient)
    {
        _chatClient = chatClient;
        _sessionState = new ProviderSessionState<UserInfo>(
            _ => LoadFromDisk(),   // ← 启动时从磁盘恢复
            nameof(UserInfoMemory));
    }

    // ── 从磁盘加载
    private static UserInfo LoadFromDisk()
    {
        try
        {
            if (!File.Exists(_persistPath))
                return new UserInfo();

            var json = File.ReadAllText(_persistPath);
            return JsonConvert.DeserializeObject<UserInfo>(json)
                   ?? new UserInfo();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[UserInfoMemory] 加载失败，使用空对象: {ex.Message}");
            return new UserInfo();
        }
    }

    // ── 保存到磁盘
    private static void SaveToDisk(UserInfo info)
    {
        try
        {
            var json = JsonConvert.SerializeObject(info);
            File.WriteAllText(_persistPath, json);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[UserInfoMemory] 保存失败: {ex.Message}");
        }
    }

    public override IReadOnlyList<string> StateKeys =>
        _stateKeys ??= [_sessionState.StateKey];

    public UserInfo GetUserInfo(AgentSession session) =>
        _sessionState.GetOrInitializeState(session);

    public void SetUserInfo(AgentSession session, UserInfo userInfo)
    {
        _sessionState.SaveState(session, userInfo);
        SaveToDisk(userInfo);   // ← 同步写盘
    }

    protected override async ValueTask StoreAIContextAsync(
        InvokedContext context, CancellationToken ct = default)
    {
        var userInfo = _sessionState.GetOrInitializeState(context.Session);

        if ((userInfo.UserName is null || userInfo.UserAge is null)
            && context.RequestMessages.Any(x => x.Role == ChatRole.User))
        {
            try
            {
                var result = await _chatClient.GetResponseAsync<UserInfo>(
                    context.RequestMessages,
                    new ChatOptions
                    {
                        Instructions =
                            "Extract the user's name and age from the message if present. " +
                            "Return ONLY valid JSON like {\"UserName\":\"Alice\",\"UserAge\":30}. " +
                            "If not present use null, e.g. {\"UserName\":null,\"UserAge\":null}."
                    },
                    cancellationToken: ct);
                string rawJson = result.Text ?? "";
                rawJson = CleanJsonString(rawJson);
                var extracted = JsonConvert.DeserializeObject<UnitTestContext>(rawJson);
                if (extracted != null)
                {
                    // 更新 ctx 逻辑...

                    userInfo.UserName ??= result.Result.UserName;
                    userInfo.UserAge ??= result.Result.UserAge;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[UserInfoMemory] 结构化提取失败，已跳过: {ex.Message}");
            }

            _sessionState.SaveState(context.Session, userInfo);
            SaveToDisk(userInfo);   // ← 提取到新信息后写盘
        }
    }

    // 辅助方法：清洗 Markdown JSON 标签
    private string CleanJsonString(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "{}";

        // 正则匹配：去掉 ```json ... ``` 或 ``` ... ```
        var match = Regex.Match(input, @"```(?:json)?\s*(.*)\s*```", RegexOptions.Singleline);
        if (match.Success)
        {
            return match.Groups[1].Value.Trim();
        }

        return input.Trim();
    }

    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
    {
        var userInfo = _sessionState.GetOrInitializeState(context.Session);
        var sb = new StringBuilder();

        sb.AppendLine(
            userInfo.UserName is null
                ? "Ask the user for their name and politely decline to answer any questions until they provide it."
                : $"The user's name is {userInfo.UserName}.");

        sb.AppendLine(
            userInfo.UserAge is null
                ? "Ask the user for their age and politely decline to answer any questions until they provide it."
                : $"The user's age is {userInfo.UserAge}.");

        return ValueTask.FromResult(new AIContext { Instructions = sb.ToString() });
    }

    // ── 手动清除（UI"重置记忆"按钮调用）
    public void ClearPersisted(AgentSession session)
    {
        var empty = new UserInfo();
        _sessionState.SaveState(session, empty);
        SaveToDisk(empty);
    }
}

