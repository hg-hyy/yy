using System;
using System.Collections.Generic;
using System.Text;

namespace Core.Models;

// 追踪器中存储的单条记录：用例 ID + 用例名称 + 被测方法/功能
public record TrackedTestCase(
    string Id,              // 对应 c.id（修正为 c.Id）
    string CaseName,        // 用于 LastGeneratedCaseName
    string TestedMethod     // 对应 c.TestedMethod
);

