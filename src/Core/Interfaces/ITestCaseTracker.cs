using Core.Models;
using System;
using System.Collections.Generic;
using System.Text;

namespace Core.Interfaces;

// 追踪当前 AI 会话期间已生成/操作的测试用例，
public interface ITestCaseTracker
{
    // ✅ 从 IReadOnlyList<string> 改为 IReadOnlyList<TrackedTestCase>
    IReadOnlyList<TrackedTestCase> GeneratedCases { get; }

    string? LastGeneratedCaseName { get; }

    // ✅ 增加 testedMethod 参数（有默认值，不破坏现有调用）
    void Track(string caseId, string caseName, string testedMethod = "");

    void Clear();
}
