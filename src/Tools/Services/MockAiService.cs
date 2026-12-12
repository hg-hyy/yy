namespace Tools.Services;

// ══════════════════════════════════════════
// Mock AI 服务（集成时替换为真实实现）
// ══════════════════════════════════════════
public class MockAiService
{
    public async Task<string> GetCompletionAsync(string prompt)
    {
        await Task.Delay(1500);

        // 根据输入关键字返回不同模板
        if (prompt.Contains("登录") || prompt.Contains("login"))
            return """
                {
                  "name": "登录验证流程",
                  "nodes": [
                    {"id":"node_1","type":"Start","title":"开始","x":80,"y":300,"config":{}},
                    {"id":"node_2","type":"Login","title":"用户登录","x":340,"y":300,"config":{"loginUrl":"https://api.example.com/login","username":"admin","password":"password123","tokenPath":"$.data.token"}},
                    {"id":"node_3","type":"HttpRequest","title":"获取用户信息","x":600,"y":300,"config":{"httpMethod":"GET","httpUrl":"https://api.example.com/me"}},
                    {"id":"node_4","type":"Assertion","title":"验证用户名","x":860,"y":300,"config":{"assertPath":"$.data.username","assertOperator":"equals","assertExpected":"admin"}},
                    {"id":"node_5","type":"End","title":"结束","x":1120,"y":300,"config":{}}
                  ],
                  "connections": [
                    {"id":"c1","sourceNodeId":"node_1","targetNodeId":"node_2"},
                    {"id":"c2","sourceNodeId":"node_2","targetNodeId":"node_3"},
                    {"id":"c3","sourceNodeId":"node_3","targetNodeId":"node_4"},
                    {"id":"c4","sourceNodeId":"node_4","targetNodeId":"node_5"}
                  ]
                }
                """;

        return """
            {
              "name": "AI 生成测试流程",
              "nodes": [
                {"id":"node_1","type":"Start","title":"开始","x":80,"y":300,"config":{}},
                {"id":"node_2","type":"HttpRequest","title":"发送请求","x":340,"y":300,"config":{"httpMethod":"GET","httpUrl":"https://jsonplaceholder.typicode.com/posts/1"}},
                {"id":"node_3","type":"Assertion","title":"验证状态","x":600,"y":300,"config":{"assertPath":"$.id","assertOperator":"equals","assertExpected":"1"}},
                {"id":"node_4","type":"Log","title":"记录结果","x":860,"y":300,"config":{"logMessage":"测试通过：${__last_response__}"}},
                {"id":"node_5","type":"End","title":"结束","x":1120,"y":300,"config":{}}
              ],
              "connections": [
                {"id":"c1","sourceNodeId":"node_1","targetNodeId":"node_2"},
                {"id":"c2","sourceNodeId":"node_2","targetNodeId":"node_3"},
                {"id":"c3","sourceNodeId":"node_3","targetNodeId":"node_4"},
                {"id":"c4","sourceNodeId":"node_4","targetNodeId":"node_5"}
              ]
            }
            """;
    }
}

