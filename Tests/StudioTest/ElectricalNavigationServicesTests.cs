// ─────────────────────────────────────────────────────────────────────────────
// ElectricalNavigationServicesTests —— 2026-11-13 接缝收敛「第三期：先拆状态，再搬逻辑」
// 从 ViewModel 上移到 Services 的两块导航/报表逻辑的单测。
//
// 为什么能测了：改造前它们是 1.1 万行 ViewModel 里的 private 方法，且直接读
// `ActiveNavTab` / `_currentTab` / `ActiveProject` / `DeviceTreeNodes` 这些 UI 状态，
// 想测就必须 new 一个真 VM（Prism 容器 + 画布宿主 + 演示工程播种）——所以从来没人测。
// 这两块被选中先搬，正是因为它们是"纯数据变换"：把状态变成参数之后就没有 UI 依赖了。
//   ① ElectricalDeviceTreeBuilder.BuildProjectTree —— 设备导航树（IEC 81346 层级 / 去重 / 筛选 / 复合设备展开）
//   ② TableMacroContextBuilder.Build              —— 工程表单宏上下文（$(PROJECT_NAME) …）
// ─────────────────────────────────────────────────────────────────────────────

using Core.Models;
using ElectricalModule.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class ElectricalNavigationServicesTests
{
    // ══════════════════ 造数据的小工具 ══════════════════

    private static DiagramTabItem Page(string cellsJson, string hLevel = "", string loc = "",
        string id = "p1", int index = 1)
        => new()
        {
            Id = id,
            Title = "第" + index + "页",
            HigherLevel = hLevel,
            Location = loc,
            DocType = "EFS1",
            PageIndex = index,
            JsonContent = "{\"cells\":[" + cellsJson + "]}",
        };

    // ★ 拼接而非内插原始字符串：JSON 里连续的 `}` 会和 `$$"""` 的插值定界符打架（CS9007）。
    private static string Cell(string id, string symbolType, string label, string extraAttrs = "")
    {
        var data = "{\"symbolType\":\"" + symbolType + "\",\"label\":\"" + label + "\"}";
        return "{\"id\":\"" + id + "\",\"shape\":\"electrical-symbol\""
               + ",\"data\":" + data + ",\"attrs\":{" + extraAttrs + "}}";
    }

    private static string StripCell(string id, string strip, string seq)
        => Cell(id, "Terminal", seq, "\"stripTag\":{\"text\":\"" + strip + "\"}");

    private static IEnumerable<DeviceTreeNode> Walk(DeviceTreeNode node)
    {
        yield return node;
        foreach (var child in node.Children)
            foreach (var x in Walk(child))
                yield return x;
    }

    private static List<DeviceTreeNode> Devices(DeviceTreeNode root)
        => Walk(root).Where(n => n.NodeType == "Device").ToList();

    private static DeviceTreeNode? Node(DeviceTreeNode root, string nodeType, string name)
        => Walk(root).FirstOrDefault(n => n.NodeType == nodeType && n.Name == name);

    // ══════════════════ ① 设备导航树 ══════════════════

    [Fact]
    public void Build_空工程只有工程根()
    {
        var project = new ElectricalProjectModel { ProjectName = "空工程" };

        var root = ElectricalDeviceTreeBuilder.BuildProjectTree(project);

        root.NodeType.Should().Be("Project");
        root.DisplayText.Should().Be("空工程");
        root.Children.Should().BeEmpty();
    }

    [Fact]
    public void Build_无高层代号的设备按位置代号聚合()
    {
        var project = new ElectricalProjectModel { ProjectName = "P" };
        project.Pages.Add(Page(string.Join(",", Cell("c1", "CircuitBreaker", "-QF0")), loc: "GPDB", id: "p1"));
        project.Pages.Add(Page(string.Join(",", Cell("c2", "Contactor", "-KM1")), loc: "GPDB", id: "p2", index: 2));
        project.Pages.Add(Page(string.Join(",", Cell("c3", "Contactor", "-KM2")), loc: "ACB", id: "p3", index: 3));

        var root = ElectricalDeviceTreeBuilder.BuildProjectTree(project);

        root.Children.Should().HaveCount(2, "两个位置代号 ⇒ 两个 + 节点");
        var gpdb = Node(root, "Location", "GPDB")!;
        gpdb.DisplayText.Should().Be("+ GPDB");
        gpdb.Children.Select(c => c.Name).Should().BeEquivalentTo(new[] { "-QF0", "-KM1" });
        gpdb.Children.Should().OnlyContain(c => c.IsPlaced && c.CanLocate);

        // ★ 设备位号显示必须补 '-'（画布 data.label 常常不带前缀，EPLAN 树里统一带）
        gpdb.Children.First(c => c.Name == "-QF0").DisplayText.Should().Be("-QF0");
    }

    [Fact]
    public void Build_无结构标识符区用灰色方块图标区分()
    {
        var project = new ElectricalProjectModel { ProjectName = "P" };
        project.Pages.Add(Page(Cell("c1", "CircuitBreaker", "-QF0")));

        var root = ElectricalDeviceTreeBuilder.BuildProjectTree(project);

        var unassigned = root.Children.Should().ContainSingle().Subject;
        unassigned.NodeType.Should().Be("Location");
        unassigned.DisplayText.Should().Be("无结构标识符");
        unassigned.Name.Should().Be("无结构标识符");
        unassigned.IconGlyph.Should().Be("□");
        unassigned.HLevel.Should().BeEmpty("在它上面右键新建 ⇒ 新设备无结构标识符");
        unassigned.Location.Should().BeEmpty();
    }

    [Fact]
    public void Build_带高层代号时按_高层_位置_设备_三级嵌套且显示结构描述()
    {
        var project = new ElectricalProjectModel { ProjectName = "P" };
        project.StructureManager.HigherLevelFunctions.Add(
            new StructureIdentifierItem { Code = "GP", Description = "公共电源" });
        project.StructureManager.MountingLocations.Add(
            new StructureIdentifierItem { Code = "GPDB", Description = "公共配电柜" });
        project.Pages.Add(Page(Cell("c1", "CircuitBreaker", "-QF0"), hLevel: "GP", loc: "GPDB"));

        var root = ElectricalDeviceTreeBuilder.BuildProjectTree(project);

        var h = root.Children.Should().ContainSingle().Subject;
        h.NodeType.Should().Be("HigherLevel");
        h.DisplayText.Should().Be("≡ GP (公共电源)", "有描述就拼进去，没有就只显示代号");
        h.HLevel.Should().Be("GP");
        h.Location.Should().BeEmpty("高级节点的位置由下一级承担，否则右键新建会带出重复结构");

        var loc = h.Children.Should().ContainSingle().Subject;
        loc.DisplayText.Should().Be("+ GPDB (公共配电柜)");
        loc.HLevel.Should().Be("GP", "位置节点要能同时给出高层代号，右键新建才继承得全");
        loc.Location.Should().Be("GPDB");

        var dev = loc.Children.Should().ContainSingle().Subject;
        dev.NodeType.Should().Be("Device");
        dev.HLevel.Should().Be("GP");
        dev.Location.Should().Be("GPDB");
        dev.TargetPageId.Should().Be("p1");
        dev.TargetCellId.Should().Be("c1");
    }

    [Fact]
    public void Build_同一设备的两种表示去重_原理图表示优先于2D布局()
    {
        var project = new ElectricalProjectModel { ProjectName = "P" };
        // ★ 故意把 Graph_ 放前面：去重必须"后来者胜"——2D 布局表示不许盖掉原理图表示
        project.Pages.Add(Page(string.Join(",",
            Cell("graph1", "Graph_Breaker_1P", "-QF0"),
            Cell("sch1", "Breaker_1P", "-QF0")), loc: "GPDB"));

        var root = ElectricalDeviceTreeBuilder.BuildProjectTree(project);

        // 前置事实：画布上确实是两个图元（否则"去重成功"是空断言 —— 准入规则误杀也会让本测通过）
        project.Pages.SelectMany(p => ElectricalDeviceLedger.ExtractDevicesFromPage(p))
            .Should().HaveCount(2);

        var dev = Devices(root).Should().ContainSingle().Subject;
        dev.TargetCellId.Should().Be("sch1", "原理图表示优先（双击要跳到能编辑的那张图元）");
    }

    [Fact]
    public void Build_复合设备跨页合并子项_端子一片都不丢()
    {
        var project = new ElectricalProjectModel { ProjectName = "P" };
        project.Pages.Add(Page(string.Join(",", StripCell("t1", "XT21", "1"), StripCell("t2", "XT21", "2")),
            loc: "JB3", id: "p1"));
        project.Pages.Add(Page(string.Join(",", StripCell("t3", "XT21", "3"), StripCell("t4", "XT21", "4")),
            loc: "JB3", id: "p2", index: 2));

        var root = ElectricalDeviceTreeBuilder.BuildProjectTree(project);

        // 前置事实：两页各两片端子 = 4 条条目都进了台账（否则"合并成功"是空断言）
        project.Pages.SelectMany(p => ElectricalDeviceLedger.ExtractDevicesFromPage(p))
            .Should().HaveCount(4);

        var dev = Devices(root).Should().ContainSingle().Subject;
        dev.DeviceCategory.Should().Be("TerminalStrip");
        var pins = dev.Children.Where(c => c.NodeType == "TerminalPin").ToList();
        pins.Select(p => p.DisplayText).Should().BeEquivalentTo(new[] { "1", "2", "3", "4" },
            "★ 一个端子排的端子分散在多页 —— 去重时若只留一个，后几页的端子会整批丢掉");
        dev.Children.Should().Contain(c => c.NodeType == "DeviceDefinition",
            "EPLAN 树里复合设备第一行是定义行");
    }

    [Fact]
    public void Build_母线连接点与电缆芯线各自成为可定位子项()
    {
        var project = new ElectricalProjectModel { ProjectName = "P" };
        project.Pages.Add(Page(string.Join(",",
            "{\"id\":\"b1\",\"shape\":\"electrical-symbol\",\"data\":{\"symbolType\":\"Ground_Busbar\",\"label\":\"PE 母排\"},"
            + "\"attrs\":{\"bolt0\":{\"text\":\"1\"},\"bolt1\":{\"text\":\"2\"}}}",
            Cell("w1", "Cable_Definition_Line", "-W2",
                "\"colorMark1\":{\"text\":\"BK\"},\"colorMark2\":{\"text\":\"GNYE\"}")), loc: "JB3"));

        var root = ElectricalDeviceTreeBuilder.BuildProjectTree(project);

        var bus = Devices(root).First(d => d.DeviceCategory == "Busbar");
        bus.Children.Count(c => c.NodeType == "BusbarPin").Should().Be(2, "bolt0/bolt1 ⇒ 2 个分接连接点");

        var cable = Devices(root).First(d => d.DeviceCategory == "Cable");
        cable.Children.Where(c => c.NodeType == "CableCore").Select(c => c.DisplayText)
            .Should().BeEquivalentTo(new[] { "BK", "GNYE PE" }, "GNYE 按 IEC 惯例标 PE");
    }

    [Fact]
    public void Build_设备库已定义未放置的实体也上树_灰色方块不可定位()
    {
        var project = new ElectricalProjectModel { ProjectName = "P" };
        project.DeviceDefinitions.Add(new DeviceDefinitionModel
        {
            DisplayTag = "-K9",
            HigherLevel = "GP",
            Location = "GPDB",
            FunctionText = "中间继电器",
        });

        var root = ElectricalDeviceTreeBuilder.BuildProjectTree(project);

        var dev = Node(root, "Device", "-K9")!;
        dev.IsPlaced.Should().BeFalse();
        dev.IconGlyph.Should().Be("□");
        dev.SubText.Should().Be("中间继电器");
        dev.CanLocate.Should().BeFalse("还没落画布 ⇒ 双击只提示不跳转");
        dev.HLevel.Should().Be("GP");
        dev.Location.Should().Be("GPDB");
    }

    [Fact]
    public void Build_设备库与画布同一位号不重复上树()
    {
        var project = new ElectricalProjectModel { ProjectName = "P" };
        project.Pages.Add(Page(Cell("c1", "CircuitBreaker", "-QF0"), loc: "GPDB"));
        project.DeviceDefinitions.Add(new DeviceDefinitionModel { DisplayTag = "-QF0", Location = "GPDB" });

        var root = ElectricalDeviceTreeBuilder.BuildProjectTree(project);

        Devices(root).Should().ContainSingle("同一位号只算一台设备（库已建档 + 画布已放置）");
        Devices(root)[0].IsPlaced.Should().BeTrue();
    }

    [Fact]
    public void Build_筛选器只保留对应放置状态()
    {
        var project = new ElectricalProjectModel { ProjectName = "P" };
        project.Pages.Add(Page(Cell("c1", "CircuitBreaker", "-QF0"), loc: "GPDB"));
        project.DeviceDefinitions.Add(new DeviceDefinitionModel { DisplayTag = "-K9", Location = "GPDB" });

        ElectricalDeviceTreeBuilder.BuildProjectTree(project, filterIndex: 0)
            .Children.SelectMany(c => c.Children).Should().HaveCount(2, "0 = 全部");
        ElectricalDeviceTreeBuilder.BuildProjectTree(project, filterIndex: 1)
            .Children.SelectMany(c => c.Children).Should().OnlyContain(n => n.IsPlaced, "1 = 仅已放置");
        ElectricalDeviceTreeBuilder.BuildProjectTree(project, filterIndex: 2)
            .Children.SelectMany(c => c.Children).Should().OnlyContain(n => !n.IsPlaced, "2 = 仅未放置");
    }

    [Fact]
    public void Build_符号库可读名兜底为次级说明()
    {
        var project = new ElectricalProjectModel { ProjectName = "P" };
        project.Pages.Add(Page(Cell("c1", "Breaker_1P", "-QF0"), loc: "GPDB"));

        var root = ElectricalDeviceTreeBuilder.BuildProjectTree(project, 0,
            type => type == "Breaker_1P" ? "断路器" : "");

        Node(root, "Device", "-QF0")!.SubText.Should().Be("断路器",
            "功能文本为空时退化为符号库可读名（EPLAN 设备导航器同款）");
    }

    [Fact]
    public void Build_坏JSON页不抛异常()
    {
        var project = new ElectricalProjectModel { ProjectName = "P" };
        project.Pages.Add(new DiagramTabItem { Id = "bad", JsonContent = "{ not json" });

        var root = ElectricalDeviceTreeBuilder.BuildProjectTree(project);

        root.Children.Should().BeEmpty("坏图纸跳过，绝不连坐整棵树 —— 铁律 46");
    }

    [Fact]
    public void FormatDeviceTag_补横杠_结构标识符原样返回()
    {
        ElectricalDeviceTreeBuilder.FormatDeviceTag("QF0").Should().Be("-QF0");
        ElectricalDeviceTreeBuilder.FormatDeviceTag("-K1").Should().Be("-K1");
        ElectricalDeviceTreeBuilder.FormatDeviceTag("  KM1 ").Should().Be("-KM1");
        ElectricalDeviceTreeBuilder.FormatDeviceTag("+GPDB").Should().Be("+GPDB");
        ElectricalDeviceTreeBuilder.FormatDeviceTag("=GP+DB").Should().Be("=GP+DB");
        ElectricalDeviceTreeBuilder.FormatDeviceTag("").Should().BeEmpty();
        ElectricalDeviceTreeBuilder.FormatDeviceTag(null).Should().BeEmpty();
    }

    [Fact]
    public void NormalizeTag_去横杠且转大写()
    {
        ElectricalDeviceTreeBuilder.NormalizeTag("-qf0").Should().Be("QF0");
        ElectricalDeviceTreeBuilder.NormalizeTag(" QF0 ").Should().Be("QF0");
        ElectricalDeviceTreeBuilder.NormalizeTag("XT21").Should().Be("XT21");
        ElectricalDeviceTreeBuilder.NormalizeTag(null).Should().BeEmpty();
    }

    // ══════════════════ ② 工程表单宏上下文 ══════════════════

    private static ElectricalProjectModel MacroProject()
    {
        var project = new ElectricalProjectModel { ProjectName = "恒压供水" };
        project.ProjectProperties.Add(new ProjectPropertyRow { Name = "项目描述", Value = " 预处理小型化电气图 " });
        project.ProjectProperties.Add(new ProjectPropertyRow { Name = "项目编号", Value = "2026-001" });
        project.ProjectProperties.Add(new ProjectPropertyRow { Name = "公司", Value = "某某电气" });
        project.ProjectProperties.Add(new ProjectPropertyRow { Name = "模板", Value = "" });   // 空值
        return project;
    }

    [Fact]
    public void Macro_工程属性映射到宏键且空值不写入()
    {
        var ctx = TableMacroContextBuilder.Build(MacroProject(), null, "恒压供水");

        ctx["PROJECT_NAME"].Should().Be("恒压供水");
        ctx["PROJECT_DESC"].Should().Be("预处理小型化电气图", "取值要去首尾空白");
        ctx["PROJECT_NO"].Should().Be("2026-001");
        ctx["COMPANY"].Should().Be("某某电气");
        ctx["MANUFACTURER"].Should().Be("某某电气", "制造商与公司同源（模板里两个宏都指向企业名）");
        ctx.Should().NotContainKey("PROJECT_TYPE",
            "空值不写入 ⇒ 前端保留原占位符，好过写进空白");
        ctx.Should().NotContainKey("PROJECT_MANAGER");
    }

    [Fact]
    public void Macro_日期宏用当天()
    {
        var ctx = TableMacroContextBuilder.Build(null, null, "P");
        var today = DateTime.Now.ToString("yyyy/MM/dd");

        ctx["DATE_TODAY"].Should().Be(today);
        ctx["DATE_EDIT"].Should().Be(today);
    }

    [Fact]
    public void Macro_页级宏跟随当前图纸_页号大于0才写()
    {
        var tab = new DiagramTabItem
        {
            PageName = "380V 主电源进线与分配",
            PageType = "原理图",
            HigherLevel = "GP",
            Location = "GPDB",
            DocType = "EFS1",
            TableFormName = "封面",
            PageIndex = 3,
        };

        var ctx = TableMacroContextBuilder.Build(MacroProject(), tab, "恒压供水");

        ctx["PAGE_NAME"].Should().Be("380V 主电源进线与分配");
        ctx["PAGE_TYPE"].Should().Be("原理图");
        ctx["HIGH_LEVEL"].Should().Be("GP");
        ctx["LOCATION"].Should().Be("GPDB");
        ctx["DOC_TYPE"].Should().Be("EFS1");
        ctx["FORM_NAME"].Should().Be("封面");
        ctx["PAGE_INDEX"].Should().Be("3");
    }

    [Fact]
    public void Macro_页号为0不写PAGE_INDEX_未打开图纸不写页级宏()
    {
        var project = MacroProject();
        project.Pages.Add(Page(Cell("c1", "CircuitBreaker", "-QF0")));

        var zeroIndex = TableMacroContextBuilder.Build(project,
            new DiagramTabItem { PageIndex = 0 }, "P");
        zeroIndex.Should().NotContainKey("PAGE_INDEX", "0 是「尚未生成页号」，写进报表就是假的");

        var noPage = TableMacroContextBuilder.Build(project, null, "P");
        noPage.Should().NotContainKey("PAGE_NAME");
        noPage["PAGE_COUNT"].Should().Be("1", "工程级宏与是否有当前图纸无关");
    }

    [Fact]
    public void Macro_无工程时只有工程名兜底不抛异常()
    {
        var ctx = TableMacroContextBuilder.Build(null, null, "新建工程");

        ctx["PROJECT_NAME"].Should().Be("新建工程");
        ctx.Should().NotContainKey("PROJECT_DESC");
        ctx.Should().NotContainKey("PAGE_COUNT");
    }
}
