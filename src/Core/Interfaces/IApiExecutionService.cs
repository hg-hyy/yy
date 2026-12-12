

using Core.Models;

namespace Core.Services;

public interface IApiExecutionService
{
    Task<ApiResponseModel> ExecuteAsync(ApiRequestModel request);
}

// 示例：MQTT 执行器
public class MqttExecutionService : IApiExecutionService
{
    public async Task<ApiResponseModel> ExecuteAsync(ApiRequestModel request)
    {
        // 使用 MQTTnet 库实现逻辑
        // 1. 连接 Broker
        // 2. 发布或订阅消息
        // 3. 返回结果
        return new ApiResponseModel { RawBody = "MQTT Message Sent" };
    }
}
