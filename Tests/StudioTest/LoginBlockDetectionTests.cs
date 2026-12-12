// ─────────────────────────────────────────────────────────────────────────────
// LoginBlockDetectionTests —— 登录块识别必须认「锚点」，不能只看逐步语义（2026-10-30）
//
// 背景（用户实测）：「录制步骤，测试失败，登录这一关浪费很多时间，登录应该交给框架直接执行」。
//   框架侧其实已经做对了：TestRunViewModel 在**用例循环之前**调一次
//   LoginService.EnsureLoginAsync（跑批全程只登录一次），执行每条用例时还会
//   `loginBlockEnd = IsLoggedIn ? CalcLoginBlockEnd(item) : 0` 整块跳过登录步骤。
//   失效点在判定本身：旧实现「从首步起逐步连续命中登录步，遇首个非登录步即止」，
//   而真实录制出来的登录链是：
//       1 click  form i                       ← 点密码框的眼睛图标，无任何登录语义
//       2 type   placeholder:请输入密码
//       3 click  form i
//       4 click_by_text 登录                   ← 唯一的登录语义锚点
//       5 click_by_text 数据查询               ← 业务从这里开始
//   第 1 步就 break ⇒ end=0 ⇒ 整块不跳过 ⇒ 框架已登录、用例又跑一遍登录。
//   这既慢（每轮多花一次登录）又脆（`form i` 图标位置/可见性一变就失败）。
//
// 本测试锁的契约：
//   ① 锚点法：前 N 步内取**最后一个**强登录锚点，前面无业务动作即整段成立；
//   ② 取最后一个：只取第一个会把「点击登录」那步留在用例里；
//   ③ 业务用例（点「登录管理」菜单 / 改密码）必须仍判 0；
//   ④ 录制器把聚焦动作录成 `click_by_text {"text":"请输入登录名"}` 时不算业务动作。
//
// ★ 纯内存，不启浏览器。
// ─────────────────────────────────────────────────────────────────────────────

using Core.Enums;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class LoginBlockDetectionTests
{
    private static TestCaseItem NewItem(params (string Action, string Tool, string Args)[] steps)
    {
        var item = new TestCaseItem { Id = "T", Name = "T" };
        int n = 1;
        foreach (var (action, tool, args) in steps)
        {
            item.TestCaseSteps.Add(new TestCaseStep
            {
                StepNumber = n++,
                StepAction = action,
                ToolName = tool,
                ToolArgs = args,
                Status = TestStepStatus.NotRun,
                ExecutionMode = StepExecutionMode.Auto,
                Source = StepSource.Codegen,
                MaxRetries = 3,
                TimeoutMs = 10000
            });
        }
        return item;
    }

    /// 用户 2026-10-30 实测录制形态（工作区真实产物，逐字复刻）
    private static TestCaseItem RealRecorded() => NewItem(
        ("点击元素: form i", "click", """{"selector":"form i"}"""),
        ("在输入框输入「aqscwg@OPC1」", "type", """{"selector":"placeholder:请输入密码","text":"aqscwg@OPC1"}"""),
        ("点击元素: form i", "click", """{"selector":"form i"}"""),
        ("点击「登录」", "click_by_text", """{"text":"登录"}"""),
        ("点击「数据查询」", "click_by_text", """{"text":"数据查询"}"""),
        ("在输入框输入「TAG2」", "type", """{"selector":"placeholder:请输入标签点","text":"TAG2"}"""),
        ("点击「查询」", "click_by_text", """{"text":"查询"}"""),
        ("点击「历史查询」", "click_by_text", """{"text":"历史查询"}"""),
        ("点击「查询」", "click_by_text", """{"text":"查询"}"""));

    [Fact]
    public void CalcLoginBlockEnd_ShouldDetectRealRecordedLoginBlock()
    {
        // 旧实现这里返回 0（首步 form i 就 break）→ 登录块整块漏判
        TestCase.CalcLoginBlockEnd(RealRecorded()).Should().Be(4);
    }

    [Fact]
    public void StripLoginBlock_ShouldRemoveWholeLoginChain()
    {
        var item = RealRecorded();
        TestCase.StripLoginBlock(item).Should().Be(4);

        item.TestCaseSteps.Should().HaveCount(5);
        item.TestCaseSteps[0].StepAction.Should().Contain("数据查询");
        item.TestCaseSteps[1].ToolArgs.Should().Contain("TAG2");
        item.TestCaseSteps.Select(s => s.StepNumber).Should().Equal(1, 2, 3, 4, 5);

        // 剥离后不再是登录块，且业务步原样保留
        TestCase.CalcLoginBlockEnd(item).Should().Be(0);
    }

    [Fact]
    public void CalcLoginBlockEnd_ShouldUseLastAnchor_NotFirst()
    {
        // 密码输入(2) 与 点击登录(4) 都是锚点：必须取最后一个，
        // 否则「点击登录」留在用例里 → 框架已登录还去点一次登录按钮
        var item = NewItem(
            ("点击元素: form i", "click", """{"selector":"form i"}"""),
            ("在密码框输入", "type", """{"selector":"placeholder:请输入密码","text":"x"}"""),
            ("点击元素: form i", "click", """{"selector":"form i"}"""),
            ("点击「登录」", "click_by_text", """{"text":"登录"}"""),
            ("点击「采集配置」", "click_by_text", """{"text":"采集配置"}"""));

        TestCase.CalcLoginBlockEnd(item).Should().Be(4);
    }

    [Fact]
    public void CalcLoginBlockEnd_ShouldIgnoreBusinessUseCaseWithLoginMenu()
    {
        // 业务用例：点「登录管理」菜单 → 断言登录日志 → 点查询
        var item = NewItem(
            ("点击左侧菜单「登录管理」", "click_by_text", """{"text":"登录管理"}"""),
            ("验证登录日志已记录", "assert", """{"selector":"body","type":"text","expected":"login"}"""),
            ("点击「查询」", "click_by_text", """{"text":"查询"}"""));

        TestCase.CalcLoginBlockEnd(item).Should().Be(0);
        TestCase.StripLoginBlock(item).Should().Be(0);
    }

    [Fact]
    public void CalcLoginBlockEnd_ShouldRejectWhenBusinessActionBeforeAnchor()
    {
        // 改密码场景：先点菜单进业务页，再往「密码」框输入 —— 锚点前已有业务动作 ⇒ 不是登录块
        var item = NewItem(
            ("点击左侧菜单「用户管理」", "click_by_text", """{"text":"用户管理"}"""),
            ("在密码框输入", "type", """{"selector":"placeholder:请输入密码","text":"newpass"}"""),
            ("点击「保存」", "click_by_text", """{"text":"保存"}"""));

        TestCase.CalcLoginBlockEnd(item).Should().Be(0);
    }

    [Fact]
    public void CalcLoginBlockEnd_ShouldNotTreatNavigateToBusinessPageAsLogin()
    {
        // 导航到业务页 + 后续密码框（改密码）→ 锚点前有 navigate(非 login) ⇒ 0
        var item = NewItem(
            ("导航到用户中心", "navigate", """{"url":"https://host/index/user"}"""),
            ("在密码框输入", "type", """{"selector":"placeholder:请输入密码","text":"newpass"}"""));

        TestCase.CalcLoginBlockEnd(item).Should().Be(0);
    }

    [Fact]
    public void IsBusinessLikeStep_ShouldNotTreatPlaceholderFocusClickAsBusiness()
    {
        // 登录页把 placeholder 当标签时，录制器会录出 click_by_text{"text":"请输入登录名"}
        var focus = new TestCaseStep
        {
            StepAction = "点击「请输入登录名」",
            ToolName = "click_by_text",
            ToolArgs = """{"text":"请输入登录名"}"""
        };
        TestCase.IsBusinessLikeStep(focus).Should().BeFalse();

        var menu = new TestCaseStep
        {
            StepAction = "点击左侧菜单「采集配置」",
            ToolName = "click_by_text",
            ToolArgs = """{"text":"采集配置"}"""
        };
        TestCase.IsBusinessLikeStep(menu).Should().BeTrue();
    }

    [Fact]
    public void LoginBlock_ShouldKeepWaitAndVerifyStepsInsideBlock()
    {
        // 锚点之后紧跟的等待/登录验证并入登录块，不留给业务
        var item = NewItem(
            ("点击「登录」", "click_by_text", """{"text":"登录"}"""),
            ("等待登录成功", "wait_for_load_state", """{"state":"networkidle"}"""),
            ("检查登录是否成功", "assert", """{"selector":".avatar","type":"visible"}"""),
            ("点击「数据查询」", "click_by_text", """{"text":"数据查询"}"""));

        TestCase.CalcLoginBlockEnd(item).Should().Be(3);
        TestCase.StripLoginBlock(item).Should().Be(3);
        item.TestCaseSteps.Should().HaveCount(1);
        item.TestCaseSteps[0].StepAction.Should().Contain("数据查询");
    }

    [Fact]
    public void IsLoginCredentialStep_ShouldRecognizePlaceholderSelector()
    {
        // 动作文案只说「在输入框输入「xxx」」，线索在 selector 里
        var s = new TestCaseStep
        {
            StepAction = "在输入框输入「admin」",
            ToolName = "type",
            ToolArgs = """{"selector":"placeholder:请输入用户名","text":"admin"}"""
        };
        TestCase.IsLoginCredentialStep(s).Should().BeTrue();

        // 业务输入框不能被误判成凭据（旧版曾想放宽到 placeholder:请输入，会误伤）
        var biz = new TestCaseStep
        {
            StepAction = "在输入框输入「TAG2」",
            ToolName = "type",
            ToolArgs = """{"selector":"placeholder:请输入标签点","text":"TAG2"}"""
        };
        TestCase.IsLoginCredentialStep(biz).Should().BeFalse();
    }
}
