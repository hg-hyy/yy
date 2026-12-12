using Core.Interfaces;
using Core.Models;

namespace Tools.Services;

public class InMemoryTestCaseTracker : ITestCaseTracker
{
    private readonly List<TrackedTestCase> _cases = new();

    // ✅ 返回结构化列表
    public IReadOnlyList<TrackedTestCase> GeneratedCases => _cases;

    public string? LastGeneratedCaseName { get; private set; }

    public void Track(string caseId, string caseName, string testedMethod = "")
    {
        // 去重：同一 ID 只记录一次
        if (_cases.All(c => c.Id != caseId))
            _cases.Add(new TrackedTestCase(caseId, caseName, testedMethod));

        LastGeneratedCaseName = caseName;
    }

    public void Clear()
    {
        _cases.Clear();
        LastGeneratedCaseName = null;
    }
}

