// ─────────────────────────────────────────────────────────────────────────────
// ElectricalDomainServicesTests —— 从 VM 上移到 Services 的三块业务逻辑的单测。
//
// 为什么现在才写得出这些测试：改造前它们都是 1.2 万行 ViewModel 里的 private 方法，
// 想测就必须 new 一个真 VM（要 Prism 容器、DialogService、画布宿主、演示工程播种），
// 于是从来没人测。
//   ① ElectricalTagPolicy     —— 位号生成（-K1 / -K2 …，补空号）
//   ② ElectricalRuntimeStateStore.Merge —— 按页合并开关运行态（切页丢状态那个 bug 的回归）
//   ③ ElectricalDeviceLedger  —— 设备台账抽取（端子排归并 / 非设备图元剔除 / 页级结构继承）
// ─────────────────────────────────────────────────────────────────────────────

using Core.Models;
using ElectricalModule.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class ElectricalDomainServicesTests
{
    // ══════════════════ ① 位号规则 ══════════════════

    private static DeviceDefinitionModel Def(string letter, string displayTag) => new()
    {
        IdentifierLetter = letter,
        DisplayTag = displayTag,
    };

    [Fact]
    public void NextDeviceTag_空库从1号开始()
    {
        ElectricalTagPolicy.NextDeviceTag("K", null).Should().Be("-K1");
        ElectricalTagPolicy.NextDeviceTag("K", Array.Empty<DeviceDefinitionModel>()).Should().Be("-K1");
    }

    [Fact]
    public void NextDeviceTag_按字母递增且不重号()
    {
        var defs = new[] { Def("K", "-K1"), Def("K", "-K2") };
        ElectricalTagPolicy.NextDeviceTag("K", defs).Should().Be("-K3");
    }

    [Fact]
    public void NextDeviceTag_补空号而不是取最大值加一()
    {
        // 已有 K1 / K3 → 下一个是 K2（这是原实现的行为，别改成 max+1）
        var defs = new[] { Def("K", "-K1"), Def("K", "-K3") };
        ElectricalTagPolicy.NextDeviceTag("K", defs).Should().Be("-K2");
    }

    [Fact]
    public void NextDeviceTag_不同字母互不干扰且大小写不敏感()
    {
        var defs = new[] { Def("K", "-K1"), Def("K", "-K2"), Def("X", "-X1") };
        ElectricalTagPolicy.NextDeviceTag("K", defs).Should().Be("-K3");
        ElectricalTagPolicy.NextDeviceTag("X", defs).Should().Be("-X2");
        ElectricalTagPolicy.NextDeviceTag("k", defs).Should().Be("-k3",
            "查重不区分大小写，但输出沿用调用方给的大小写（与原实现一致）");
        ElectricalTagPolicy.NextDeviceTag("W", defs).Should().Be("-W1", "新字母不受 K/X 影响");
    }

    // ══════════════════ ② 运行态按页合并 ══════════════════

    [Fact]
    public void Merge_本页有记录则写入_其它页原样保留()
    {
        const string existing = """{"switches":{"qf0":false,"qf9":false},"pressed":{},"frTripped":{}}""";
        // 本页（第 8 页）只报了 qf9 一个开关，值为 true
        const string collected = """{"switchIds":["qf9"],"switches":{"qf9":true},"pressed":{},"frTripped":{}}""";

        var merged = ElectricalRuntimeStateStore.Merge(collected, existing, out var count);

        count.Should().Be(2, "qf0 不在本页 ⇒ 旧记录必须保留");
        merged.Should().Contain("\"qf0\":false", "★ 这就是「qf0 分闸后切页再切回来变成合闸」的回归点");
        merged.Should().Contain("\"qf9\":true");
    }

    [Fact]
    public void Merge_本页开关没有分闸记录则删除该id_不写空文件()
    {
        const string existing = """{"switches":{"qf0":false},"pressed":{},"frTripped":{}}""";
        const string collected = """{"switchIds":["qf0"],"switches":{},"pressed":{},"frTripped":{}}""";

        var merged = ElectricalRuntimeStateStore.Merge(collected, existing, out var count);

        count.Should().Be(0);
        merged.Should().NotContain("qf0", "本页已复位 ⇒ 删除该 id，但其它页的记录仍应在");
    }

    [Fact]
    public void Merge_瞬态块整块替换且不残留switchIds()
    {
        const string existing = """{"switches":{},"pressed":{"a":1},"frTripped":{"b":1}}""";
        const string collected = """{"switchIds":[],"switches":{},"pressed":{"c":1},"frTripped":{}}""";

        var merged = ElectricalRuntimeStateStore.Merge(collected, existing, out _);

        merged.Should().Contain("\"c\":1");
        merged.Should().NotContain("\"a\":1", "pressed 是瞬态，整块替换");
        merged.Should().NotContain("switchIds", "switchIds 是采集辅助字段，不落盘");
    }

    [Fact]
    public void Merge_坏数据原样返回_不抛异常()
    {
        ElectricalRuntimeStateStore.Merge("not-json", "{}", out var c1).Should().Be("not-json");
        c1.Should().Be(0);

        ElectricalRuntimeStateStore.Merge("""{"switchIds":[],"switches":{}}""", "existing-broken-json", out var c2)
            .Should().Contain("switches");
        c2.Should().Be(0);
    }

    // ══════════════════ ③ 设备台账抽取 ══════════════════

    /// <summary>造一张图纸：cells 直接给定。</summary>
    private static DiagramTabItem Page(string cellsJson) => new()
    {
        Id = "p1",
        Title = "第1页",
        HigherLevel = "GP",
        Location = "GPDB",
        DocType = "EFS1",
        PageIndex = 1,
        JsonContent = "{\"cells\":[" + cellsJson + "]}",
    };

    // ★ 用拼接而不是内插原始字符串：JSON 里连续的 `}` 会和 `$$"""` 的插值定界符打架（CS9007）。
    private static string SymbolCell(string id, string symbolType, string label,
        string extraData = "", string extraAttrs = "")
    {
        var data = "{\"symbolType\":\"" + symbolType + "\",\"label\":\"" + label + "\""
                   + (extraData.Length > 0 ? "," + extraData : "") + "}";
        return "{\"id\":\"" + id + "\",\"shape\":\"electrical-symbol\""
               + ",\"data\":" + data + ",\"attrs\":{" + extraAttrs + "}}";
    }

    [Fact]
    public void Ledger_普通设备被抽出且继承页级结构标识()
    {
        var page = Page(SymbolCell("c1", "CircuitBreaker", "-QF0"));

        var list = ElectricalDeviceLedger.ExtractDevicesFromPage(page);

        list.Should().HaveCount(1);
        list[0].Tag.Should().Be("-QF0");
        list[0].HLevel.Should().Be("GP", "图元没写结构时继承页级（实测 315/315 都靠继承）");
        list[0].Location.Should().Be("GPDB");
        list[0].Category.Should().Be("General");
        list[0].SubItems.Should().BeEmpty();
    }

    [Fact]
    public void Ledger_几何与标注图元不得进设备树()
    {
        var page = Page(string.Join(",",
            SymbolCell("c1", "Corner", ""),
            SymbolCell("c2", "TNode", ""),
            SymbolCell("c3", "TextNote", "注释"),
            SymbolCell("c4", "InterruptionPoint", "-X1"),
            SymbolCell("c5", "Table_Form", "表"),
            SymbolCell("c6", "A3_Landscape", "-F1")));

        ElectricalDeviceLedger.ExtractDevicesFromPage(page).Should().BeEmpty(
            "拐角/T/注释/中断点/表格/图框都不是电气设备实体");
    }

    [Fact]
    public void Ledger_端子排按stripTag归并成一个设备带端子子项()
    {
        // 同一排 XT21 的两片端子：attrs.stripTag 相同，label 是端子序号
        var page = Page(string.Join(",",
            SymbolCell("t1", "Terminal", "1", extraAttrs: "\"stripTag\":{\"text\":\"XT21\"}"),
            SymbolCell("t2", "Terminal", "2", extraAttrs: "\"stripTag\":{\"text\":\"XT21\"}")));

        var list = ElectricalDeviceLedger.ExtractDevicesFromPage(page);

        list.Should().HaveCount(2, "每片端子是一条设备条目（外面再按 stripTag 归并成树节点）");
        list.Should().OnlyContain(e => e.Category == "TerminalStrip");
        list.SelectMany(e => e.SubItems).Select(s => s.Tag).Should().BeEquivalentTo(new[] { "1", "2" });
        list.SelectMany(e => e.SubItems).Should().OnlyContain(s => s.NodeKind == "TerminalPin");
    }

    [Fact]
    public void Ledger_电缆芯线按cableCoreCount展开_绿黄双色标PE()
    {
        var page = Page(SymbolCell("w1", "Cable_Definition_Line", "-W2",
            extraData: "\"cableCoreCount\":3",
            extraAttrs: "\"colorMark1\":{\"text\":\"BK\"},\"colorMark2\":{\"text\":\"GNYE\"},\"colorMark3\":{\"text\":\"BU\"}"));

        var list = ElectricalDeviceLedger.ExtractDevicesFromPage(page);

        list.Should().HaveCount(1);
        list[0].Category.Should().Be("Cable");
        list[0].SubItems.Select(s => s.Tag).Should().BeEquivalentTo(new[] { "BK", "GNYE PE", "BU" });
    }

    [Fact]
    public void Ledger_坏JSON不抛异常_返回空台账()
    {
        var page = new DiagramTabItem { Id = "bad", JsonContent = "{ this is not json" };
        ElectricalDeviceLedger.ExtractDevicesFromPage(page).Should().BeEmpty();
        ElectricalDeviceLedger.ExtractDevices(new[] { page, null! }).Should().BeEmpty();
    }

    [Fact]
    public void Ledger_无位号的图元不进台账()
    {
        Page(SymbolCell("c1", "CircuitBreaker", "")).Should().NotBeNull();
        ElectricalDeviceLedger.ExtractDevicesFromPage(Page(SymbolCell("c1", "CircuitBreaker", "")))
            .Should().BeEmpty("没有位号就没有设备身份");
    }
}
