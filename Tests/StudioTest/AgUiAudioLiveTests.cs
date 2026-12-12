using System.ClientModel;
using System.Text.Json;
using Agent.Web;
using FluentAssertions;
using Microsoft.Extensions.AI;
using OpenAI;
using Xunit;

namespace StudioTest;

/// <summary>
/// 「音频模型真的听得见吗」的**活体门禁**（2026-12-01）。
///
/// <para>离线测试只能证明"请求体里是标准 wav、内容是用户录的那段声音"（见
/// <see cref="AgUiMediaEndToEndTests"/>）。剩下最后一段 —— 端点是否接受
/// <c>input_audio</c>、模型是否真的在听 —— 只能拿真模型验。这条测试就是那一步：
/// 把夹具录音走完整条链路（AG-UI 请求 → 转码 → AIContent → 真端点），
/// 只要拿到非空回答，就说明音频被接受并参与了生成（文本模型会直接 400 拒绝）。</para>
///
/// <para><b>默认跳过</b>：它要联网、要花调用方的额度，所以必须显式开
/// <c>TESTSTUDIO_AUDIO_E2E=1</c>。没有音频模型时也会跳过并说明原因 ——
/// 2026-12-01 查过仓库配置里的四个端点（edgefn / scnet / unisound），
/// <c>/v1/models</c> 里都没有音频模型，所以这条一直是 skip 状态。
/// 什么时候配了 <c>gpt-4o-audio-preview</c> / <c>qwen-omni</c> 之类，设好环境变量就能跑。</para>
/// </summary>
public class AgUiAudioLiveTests
{
    private static string FixturePath(string name)
        => Path.Combine(AppContext.BaseDirectory, "Fixtures", "audio", name);

    [Fact]
    public async Task ConfiguredAudioModel_HearsTheRecording()
    {
        if (Environment.GetEnvironmentVariable("TESTSTUDIO_AUDIO_E2E") != "1")
            Assert.Skip("离线门禁：需要 TESTSTUDIO_AUDIO_E2E=1（会真的联网调用模型）");

        var target = ResolveAudioModel();
        if (target is null)
            Assert.Skip("config.json 里没有音频模型：模型名需含 audio / omni / realtime / voice 之一");

        // ① 完整入参：真实 webm 录音（浏览器 MediaRecorder 产物）
        var webm = Convert.ToBase64String(File.ReadAllBytes(FixturePath("tone-1s.webm")));
        var req = AgentWebHost.AgUiRequest.Parse(JsonDocument.Parse(
            "{\"threadId\":\"t-live\",\"messages\":[{\"role\":\"user\",\"content\":["
            + "{\"type\":\"text\",\"text\":\"这段录音里有没有声音？只回答有或没有。\"},"
            + "{\"type\":\"audio\",\"source\":{\"type\":\"data\",\"value\":\"" + webm
            + "\",\"mimeType\":\"audio/webm;codecs=opus\"}}]}]}").RootElement);

        // ② 转码（webm/opus → 16kHz wav）
        var media = req.ExtractMedia();
        media.Contents.Should().NotBeEmpty("转码失败的话下面就不用调了：" + string.Join(" / ", media.Notes));

        // ③ 真端点
        var client = new OpenAIClient(new ApiKeyCredential(target.Value.ApiKey), new OpenAIClientOptions
        {
            Endpoint = new Uri(target.Value.Endpoint),
        }).GetChatClient(target.Value.Model).AsIChatClient();

        var response = await client.GetResponseAsync(
        [
            new ChatMessage(ChatRole.User,
            [
                new TextContent(req.ToChatRequest().Text),
                .. media.Contents,
            ]),
        ], cancellationToken: TestContext.Current.CancellationToken);

        var answer = response.Text ?? "";
        answer.Should().NotBeNullOrWhiteSpace(
            "端点接受了 input_audio 并正常生成 —— 纯文本模型会以 400 拒绝这条请求");
    }

    /// <summary>
    /// 从数据根的 <c>config.json</c> 里挑一个音频模型（模型名含 audio / omni / realtime / voice）。
    /// 也认环境变量覆盖，方便临时指到别的端点：<c>TESTSTUDIO_AUDIO_E2E_ENDPOINT/_MODEL/_KEY</c>。
    /// </summary>
    private static (string Endpoint, string Model, string ApiKey)? ResolveAudioModel()
    {
        var endpoint = Environment.GetEnvironmentVariable("TESTSTUDIO_AUDIO_E2E_ENDPOINT");
        var model = Environment.GetEnvironmentVariable("TESTSTUDIO_AUDIO_E2E_MODEL");
        var key = Environment.GetEnvironmentVariable("TESTSTUDIO_AUDIO_E2E_KEY");
        if (!string.IsNullOrWhiteSpace(endpoint) && !string.IsNullOrWhiteSpace(model)
            && !string.IsNullOrWhiteSpace(key))
            return (endpoint, model, key);

        var configPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "TestStudio", "config.json");
        if (!File.Exists(configPath)) return null;

        using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
        if (!doc.RootElement.TryGetProperty("AiModels", out var models)) return null;

        foreach (var entry in models.EnumerateObject())
        {
            var value = entry.Value;
            var name = value.TryGetProperty("Model", out var m) ? m.GetString() : null;
            if (string.IsNullOrWhiteSpace(name)) continue;

            var lower = name.ToLowerInvariant();
            if (!lower.Contains("audio") && !lower.Contains("omni")
                && !lower.Contains("realtime") && !lower.Contains("voice")) continue;

            var ep = value.TryGetProperty("Endpoint", out var e) ? e.GetString() : null;
            var apiKey = value.TryGetProperty("ApiKey", out var k) ? k.GetString() : null;
            if (string.IsNullOrWhiteSpace(ep) || string.IsNullOrWhiteSpace(apiKey)) continue;

            return (ep!, name!, apiKey!);
        }

        return null;
    }
}
