using Core.Models;
using FluentAssertions;
using Newtonsoft.Json;
using TestModule.Execution;
using Xunit;

namespace StudioTest;

/// <summary>
/// 协同执行管道的"一行一个 JSON"契约（2026-11-26 真机复现）。
/// 真实现象：产品把响应写成多行缩进 JSON，宿主 ReadLine 只拿到 "{"，报
/// "Unexpected end when reading JSON"，而服务端日志没有任何异常。
/// </summary>
[CollectionDefinition("JsonConvertDefaultSettings", DisableParallelization = true)]
public sealed class JsonConvertDefaultSettingsCollection;

[Collection("JsonConvertDefaultSettings")]
public class ExecutionPipeSerializationTests
{
    [Fact]
    public void 即使全局设置成缩进管道响应也必须单行()
    {
        var previous = JsonConvert.DefaultSettings;
        try
        {
            // 复现产品的全局设置：默认 SerializeObject 会写多行
            JsonConvert.DefaultSettings = () => new JsonSerializerSettings { Formatting = Formatting.Indented };

            var json = ExecutionPipeServer.SerializeForPipe(
                new RemoteExecResponse("probe", true, false, "状态：通过 1 条"));

            json.Should().NotContain("\r").And.NotContain("\n");
            JsonConvert.DeserializeObject<RemoteExecResponse>(json)!.Message.Should().Be("状态：通过 1 条");
        }
        finally
        {
            JsonConvert.DefaultSettings = previous;
        }
    }
}
