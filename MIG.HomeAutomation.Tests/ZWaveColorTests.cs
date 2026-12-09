using System;
using System.Collections.Generic;
using System.Linq;
using MIG.Interfaces.HomeAutomation.Commons;
using NUnit.Framework;
using ZWaveLib;
using ZWaveLib.CommandClasses;
using Driver = MIG.Interfaces.HomeAutomation.ZWave;

namespace MIG.HomeAutomation.Tests;

public class ZWaveColorTests
{
    private sealed class TestController : ZWaveController
    {
        public void Receive(NodeEvent report) => OnNodeUpdated(new NodeUpdatedEventArgs(report.Node.Id, report));
    }

    private sealed class TestDriver : Driver
    {
        public List<(string Path, object Value)> Reports { get; } = new();
        public int ModuleChanges { get; private set; }

        public TestDriver(TestController controller) : base(controller) { }

        protected override void OnInterfacePropertyChanged(string domain, string source, string description, string path, object value)
            => Reports.Add((path, value));

        protected override void OnInterfaceModulesChanged(string domain) => ModuleChanges++;
    }

    private static ZWaveNode AddLight(TestController controller, byte specificType = 2,
        GenericType genericType = GenericType.SwitchMultilevel)
    {
        var levelClass = genericType == GenericType.SwitchMultilevel ? (byte)0x26 : (byte)0x25;
        var node = new ZWaveNode(controller, 12, (byte)genericType)
        {
            NodeInformationFrame = new byte[] { 4, (byte)genericType, specificType, levelClass, 0x33 },
            SecuredNodeInformationFrame = new byte[] { levelClass, 0x33 }
        };
        node.ProtocolInfo.SpecificType = specificType;
        node.CommandClasses.Add(new NodeCommandClass(0x33, 3));
        controller.Nodes.Add(node);
        return node;
    }

    private static void Receive(TestController controller, ZWaveNode node, string hex)
    {
        var frame = Convert.FromHexString(hex);
        NodeEvent report = frame[0] switch
        {
            0x20 => new Basic().GetEvent(node, frame),
            0x25 => new SwitchBinary().GetEvent(node, frame),
            0x26 => new SwitchMultilevel().GetEvent(node, frame),
            0x33 => new ColorSwitch().GetEvent(node, frame),
            0x60 => new MultiInstance().GetEvent(node, frame),
            _ => throw new ArgumentOutOfRangeException(nameof(hex))
        };
        controller.Receive(report);
    }

    private static ResponseStatus SetHsb(TestDriver driver, string value) =>
        (ResponseStatus)driver.InterfaceControl(new MigInterfaceCommand("HomeAutomation.ZWave/12/Control.ColorHsb/" + value));

    private static void Control(TestDriver driver, string command) =>
        driver.InterfaceControl(new MigInterfaceCommand("HomeAutomation.ZWave/12/" + command));

    private static void ReportRed(TestController controller, ZWaveNode node)
    {
        Receive(controller, node, "330402FF");
        Receive(controller, node, "33040300");
        Receive(controller, node, "33040400");
    }

    // Secure commands wait in this queue for a nonce. Inspect their payloads without a serial controller.
    private static List<SecutiryPayload> Commands(ZWaveNode node) => Security.GetSecurityData(node).SecurePayload;
    private static string[] Payloads(ZWaveNode node) => Commands(node).Select(p => Convert.ToHexString(p.message)).ToArray();

    [TestCase(2, GenericType.SwitchMultilevel, "33021F", ModuleTypes.Color)]
    [TestCase(2, GenericType.SwitchBinary, "33021C", ModuleTypes.Color)]
    [TestCase(2, GenericType.SwitchMultilevel, "330203", ModuleTypes.Dimmer)]
    [TestCase(1, GenericType.SwitchBinary, "33021C", ModuleTypes.Switch)]
    public void DiscoveryClassifiesRgbLightsAndPreservesOrdinarySwitches(byte specificType, GenericType genericType,
        string supported, ModuleTypes expected)
    {
        using var controller = new TestController();
        var node = AddLight(controller, specificType, genericType);
        var driver = new TestDriver(controller);
        controller.Receive(new NodeEvent(node, EventParameter.NodeInfo, "NIF", 0));
        Assert.That(Payloads(node), Is.EqualTo(new[] { "3301" }));
        Commands(node).Clear();

        Receive(controller, node, supported);
        Assert.That((ModuleTypes)driver.GetModules().Single().CustomData.Type, Is.EqualTo(expected));
        Assert.That(driver.ModuleChanges, Is.EqualTo(expected == ModuleTypes.Color ? 1 : 0));
        var scan = Payloads(node);
        if (supported != "330203")
        {
            var levelGet = genericType == GenericType.SwitchMultilevel ? "2602" : "2502";
            Assert.That(scan, Is.EqualTo(new[] { levelGet, "330302", "330303", "330304" }));
        }
        else Assert.That(scan, Is.Empty);
    }

    [Test]
    public void ControlledColorClassIsNotDiscoveredAsASupportedClass()
    {
        using var controller = new TestController();
        var node = AddLight(controller);
        node.NodeInformationFrame = new byte[] { 4, 0x11, 0x02, 0x26, 0xef, 0x33 };
        node.SecuredNodeInformationFrame = new byte[] { 0xef, 0x33 };
        var driver = new TestDriver(controller);
        controller.Receive(new NodeEvent(node, EventParameter.NodeInfo, "NIF", 0));
        Assert.That(Payloads(node), Is.Empty);
        Assert.That(SetHsb(driver, "0,1,1").Status.ToString(), Is.EqualTo("Error"));
        Assert.That(Payloads(node), Is.Empty);
    }

    [Test]
    public void ColorReportsUseCurrentChannelsWithBrightnessFromTheLevelReport()
    {
        using var controller = new TestController();
        var node = AddLight(controller);
        var driver = new TestDriver(controller);

        Receive(controller, node, "33040280FF05");
        Receive(controller, node, "330403808005");
        Receive(controller, node, "330404000005");
        Assert.That(driver.Reports, Is.Empty);
        Receive(controller, node, "260332");
        Assert.That(driver.Reports, Does.Contain(("Status.Level", "0.5")));
        Assert.That(driver.Reports, Does.Contain(("Status.ColorHsb", "0.166667,1,0.5")));

        driver.Reports.Clear();
        Receive(controller, node, "330403004000");
        Assert.That(driver.Reports, Is.EqualTo(new[] { ("Status.ColorHsb", (object)"0,1,0.5") }));
        driver.Reports.Clear();
        Receive(controller, node, "260300");
        Assert.That(driver.Reports, Does.Contain(("Status.Level", "0")));
        Assert.That(driver.Reports.Where(e => e.Path == "Status.ColorHsb"), Is.Empty);
    }

    [TestCase("Control.Off", "Control.On")]
    [TestCase("Control.Toggle", "Control.Toggle")]
    public void PowerCommandsAndFadeReportsPreserveColorAndRestoreLevel(string off, string on)
    {
        using var controller = new TestController();
        var node = AddLight(controller);
        var driver = new TestDriver(controller);
        ReportRed(controller, node);
        Receive(controller, node, "260332");
        driver.Reports.Clear();

        Control(driver, off);
        Assert.That(driver.Reports, Is.EqualTo(new[] { ("Status.Level", (object)"0") }));
        Receive(controller, node, "26032A0003");
        Receive(controller, node, "260319");
        Receive(controller, node, "26030A");
        Receive(controller, node, "260300");
        Control(driver, on);
        Assert.That(driver.Reports.Last(), Is.EqualTo(("Status.Level", "0.5")));
        Receive(controller, node, "260305");
        Receive(controller, node, "260312");
        Receive(controller, node, "260332");
        Receive(controller, node, "26030A3202"); // delayed transition sample
        Receive(controller, node, "2603323200");
        Assert.That(driver.Reports.Where(e => e.Path == "Status.ColorHsb"), Is.Empty);
        Assert.That(Payloads(node), Is.EqualTo(new[] { "260100", "2601FF" }));

        Control(driver, off);
        Control(driver, on);
        Assert.That(driver.Reports.Last(), Is.EqualTo(("Status.Level", "0.5")));
        Receive(controller, node, "260332");
        Receive(controller, node, "260328"); // independent dimmer adjustment
        Assert.That(driver.Reports, Does.Contain(("Status.ColorHsb", "0,1,0.4")));
    }

    [Test]
    public void ExplicitZeroWhileOffAndColorAtTheRestoredLevelUpdateBrightness()
    {
        using var controller = new TestController();
        var node = AddLight(controller);
        var driver = new TestDriver(controller);
        ReportRed(controller, node);
        Receive(controller, node, "33021C");
        Control(driver, "Control.Level/42");
        Assert.That(driver.Reports, Does.Contain(("Status.ColorHsb", "0,1,0.42")));
        Control(driver, "Control.Off");
        Control(driver, "Control.Level/0");
        Assert.That(driver.Reports, Does.Contain(("Status.ColorHsb", "0,1,0")));

        driver.Reports.Clear();
        Control(driver, "Control.On");
        Receive(controller, node, "26032A");
        Assert.That(driver.Reports.Where(e => e.Path == "Status.ColorHsb"), Is.Empty);
        Assert.That(driver.Reports, Does.Contain(("Status.Level", "0.42")));
        Commands(node).Clear();
        SetHsb(driver, "0.5,1,0.42");
        Assert.That(Payloads(node), Does.Not.Contain("26012A"));
        Receive(controller, node, "33040200");
        Receive(controller, node, "330403FF");
        Receive(controller, node, "330404FF");
        Assert.That(driver.Reports.Last(), Is.EqualTo(("Status.ColorHsb", "0.5,1,0.42")));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void PowerRestoresTheLevelReportedByTheDeviceAndKeepsTheSelectedColor(bool intermediateReport)
    {
        using var controller = new TestController();
        var node = AddLight(controller);
        var driver = new TestDriver(controller);
        ReportRed(controller, node);
        Receive(controller, node, "260332");
        Control(driver, "Control.Off");
        Receive(controller, node, "260300");
        driver.Reports.Clear();
        Control(driver, "Control.On");
        if (intermediateReport) Receive(controller, node, "2603064603");
        Receive(controller, node, "2603464600");
        Assert.That(driver.Reports, Does.Contain(("Status.Level", "0.7")));
        Assert.That(driver.Reports.Where(e => e.Path == "Status.ColorHsb"), Is.Empty);

        Receive(controller, node, "33021C");
        Receive(controller, node, "2603281402"); // independent fade in progress
        Commands(node).Clear();
        SetHsb(driver, "0,1,0.7");
        Assert.That(Payloads(node), Does.Contain("260146"));
    }

    [Test]
    public void PowerReportsCannotInventBrightnessBeforeAColorLevelIsKnown()
    {
        using var controller = new TestController();
        var node = AddLight(controller);
        var driver = new TestDriver(controller);
        ReportRed(controller, node);
        Control(driver, "Control.On");
        Receive(controller, node, "2503FF");
        Receive(controller, node, "260346");
        Receive(controller, node, "260346");
        Assert.That(driver.Reports.Where(e => e.Path == "Status.ColorHsb"), Is.Empty);
        Receive(controller, node, "260332");
        Assert.That(driver.Reports, Does.Contain(("Status.ColorHsb", "0,1,0.5")));
    }

    [Test]
    public void ReportedPowerCycleKeepsBrightnessThroughBinaryAndMultilevelReports()
    {
        using var controller = new TestController();
        var node = AddLight(controller);
        var driver = new TestDriver(controller);
        ReportRed(controller, node);
        Receive(controller, node, "260332");
        driver.Reports.Clear();
        Receive(controller, node, "2603220001"); // fading off without a local command
        Receive(controller, node, "250300");
        Receive(controller, node, "2003FF");
        Receive(controller, node, "2503FF");
        Receive(controller, node, "260346");
        Receive(controller, node, "2503FF");
        Receive(controller, node, "260346");
        Assert.That(driver.Reports, Does.Contain(("Status.Level", "1")));
        Assert.That(driver.Reports.Where(e => e.Path == "Status.ColorHsb"), Is.Empty);
        Receive(controller, node, "260320");
        Assert.That(driver.Reports, Does.Contain(("Status.ColorHsb", "0,1,0.32")));
    }

    [Test]
    public void RestoreSentinelDoesNotReplaceRememberedLevelAndRawLevelIsNormalizedForColor()
    {
        using var controller = new TestController();
        var node = AddLight(controller);
        var driver = new TestDriver(controller);
        ReportRed(controller, node);
        Receive(controller, node, "260328");
        Control(driver, "Control.Off");
        Control(driver, "Control.On");
        Receive(controller, node, "2003FF");
        Control(driver, "Control.Toggle");
        Control(driver, "Control.Toggle");
        Assert.That(driver.Reports.Last(), Is.EqualTo(("Status.Level", "0.4")));
        Control(driver, "SwitchMultilevel.Set/30");
        Assert.That(driver.Reports, Does.Contain(("Status.ColorHsb", "0,1,0.3")));
    }

    [Test]
    public void ColorAndLevelReportsFromDifferentEndpointsAreNeverCombined()
    {
        using var controller = new TestController();
        var node = AddLight(controller);
        var driver = new TestDriver(controller);
        Receive(controller, node, "260332");
        Receive(controller, node, "330402FF");
        Receive(controller, node, "600D0200330403FF");
        Receive(controller, node, "33040400");
        Receive(controller, node, "600D020033040200");
        Receive(controller, node, "600D020033040400");
        Assert.That(driver.Reports.Where(e => e.Path.StartsWith("Status.ColorHsb")), Is.Empty);

        Receive(controller, node, "600D0200260319");
        Receive(controller, node, "33040300");
        Assert.That(driver.Reports, Does.Contain(("Status.Level.2", "0.25")));
        Assert.That(driver.Reports, Does.Contain(("Status.ColorHsb.2", "0.333333,1,0.25")));
        Assert.That(driver.Reports, Does.Contain(("Status.ColorHsb", "0,1,0.5")));
        driver.Reports.Clear();
        Control(driver, "Control.Off");
        Receive(controller, node, "600D0200260300");
        Receive(controller, node, "600D0200260363");
        Assert.That(driver.Reports.Where(e => e.Path.StartsWith("Status.ColorHsb")), Is.Empty);
        Receive(controller, node, "600D0200260320");
        Assert.That(driver.Reports, Does.Contain(("Status.ColorHsb.2", "0.333333,1,0.32")));
    }

    [Test]
    public void SameBrightnessSendsOnlyColorAndPublishesImmediately()
    {
        using var controller = new TestController();
        var node = AddLight(controller);
        var driver = new TestDriver(controller);
        Receive(controller, node, "26032A");
        Receive(controller, node, "33021F");
        Commands(node).Clear();
        driver.Reports.Clear();

        Assert.That(SetHsb(driver, "0.5,1,0.42").Status.ToString(), Is.EqualTo("Ok"));
        Assert.That(Payloads(node), Is.EqualTo(new[] { "330505020003FF04FF0000010000" }));
        Assert.That(driver.Reports, Is.EqualTo(new[] { ("Status.ColorHsb", (object)"0.5,1,0.42") }));
    }

    [TestCase(GenericType.SwitchMultilevel, "26032A", "1,1,0.75", "26014B", "0.75")]
    [TestCase(GenericType.SwitchBinary, "250300", "1,1,0.75", "2501FF", "1")]
    public void ChangingBrightnessSendsAnIndependentLevelCommand(GenericType genericType, string lastLevel,
        string hsb, string levelSet, string expectedLevel)
    {
        using var controller = new TestController();
        var node = AddLight(controller, genericType: genericType);
        var driver = new TestDriver(controller);
        Receive(controller, node, lastLevel);
        Receive(controller, node, "33021C");
        Commands(node).Clear();
        driver.Reports.Clear();

        Assert.That(SetHsb(driver, hsb).Status.ToString(), Is.EqualTo("Ok"));
        Assert.That(Payloads(node), Is.EqualTo(new[] { "33050302FF0300040000", levelSet }));
        Assert.That(driver.Reports, Is.EqualTo(new[] {
            ("Status.Level", (object)expectedLevel), ("Status.ColorHsb", (object)hsb)
        }));
    }

    [Test]
    public void RapidColorsPreserveBrightnessAndToggleWithoutAnyReport()
    {
        using var controller = new TestController();
        var node = AddLight(controller);
        var driver = new TestDriver(controller);
        Receive(controller, node, "33021C");
        Commands(node).Clear();
        SetHsb(driver, "0,1,0.42");
        SetHsb(driver, "0.5,1,0.42");
        SetHsb(driver, "0.25,1,0.42");
        Assert.That(driver.Reports.Select(e => e.Value), Is.EqualTo(new[] {
            "0.42", "0,1,0.42", "0.5,1,0.42", "0.25,1,0.42"
        }));
        Assert.That(Payloads(node).Select(p => p[..4]), Is.EqualTo(new[] { "3305", "2601", "3305", "3305" }));
        driver.Reports.Clear();
        Control(driver, "Control.Toggle");
        Control(driver, "Control.Toggle");
        Assert.That(driver.Reports.Select(e => e.Value), Is.EqualTo(new[] { "0", "0.42" }));
    }

    [Test]
    public void MatchingReportsDoNotRequantizeColorButDifferentReportsCorrectIt()
    {
        using var controller = new TestController();
        var node = AddLight(controller);
        var driver = new TestDriver(controller);
        Receive(controller, node, "33021C");
        Commands(node).Clear();
        SetHsb(driver, "0.25,1,0.42");
        Assert.That(driver.Reports.Last().Value, Is.EqualTo("0.25,1,0.42"));
        var rgb = Commands(node).First().message;
        driver.Reports.Clear();
        for (int i = 3; i < 9; i += 2)
            Receive(controller, node, $"3304{rgb[i]:X2}{rgb[i + 1]:X2}");
        Assert.That(driver.Reports, Is.Empty);
        Receive(controller, node, "33040200");
        Assert.That(driver.Reports.Last().Value, Is.EqualTo("0.333333,1,0.42"));
        Receive(controller, node, "260332");
        Assert.That(driver.Reports.Last(e => e.Path == "Status.ColorHsb").Value, Is.EqualTo("0.333333,1,0.5"));
        Assert.That(Payloads(node).Length, Is.EqualTo(2));
    }

    [Test]
    public async System.Threading.Tasks.Task TransitionPublishesBeforeFadeAndNeverSchedulesReads()
    {
        using var controller = new TestController();
        var node = AddLight(controller);
        var driver = new TestDriver(controller);
        Receive(controller, node, "33021C");
        Commands(node).Clear();
        SetHsb(driver, "0,1,1,1");
        Assert.That(driver.Reports.Last().Value, Is.EqualTo("0,1,1"));
        Receive(controller, node, "2603196301");
        Assert.That(driver.Reports.Last(e => e.Path == "Status.Level").Value, Is.EqualTo("0.25"));
        Receive(controller, node, "2603636300");
        await System.Threading.Tasks.Task.Delay(1200);
        Assert.That(Payloads(node), Is.EqualTo(new[] { "33050302FF0300040001", "260163" }));
        Assert.That(driver.Reports.Count(e => e.Path == "Status.ColorHsb"), Is.EqualTo(1));
    }

    [Test]
    public void ZeroBrightnessKeepsColorAndRemembersPreviousLevel()
    {
        using var controller = new TestController();
        var node = AddLight(controller);
        var driver = new TestDriver(controller);
        Receive(controller, node, "33021C");
        Receive(controller, node, "26032A");
        Commands(node).Clear();
        SetHsb(driver, "0.5,1,0");
        Assert.That(driver.Reports.Last().Value, Is.EqualTo("0.5,1,0"));
        Control(driver, "Control.Toggle");
        Assert.That(driver.Reports.Last(), Is.EqualTo(("Status.Level", "0.42")));
        Assert.That(Payloads(node), Is.EqualTo(new[] { "330503020003FF04FF00", "260100", "2601FF" }));
    }

    [Test]
    public void MissingCapabilitiesRequestDiscoveryWithoutPublishingAnInventedColor()
    {
        using var controller = new TestController();
        var node = AddLight(controller);
        var driver = new TestDriver(controller);
        Assert.That(SetHsb(driver, "0,1,1").Status.ToString(), Is.EqualTo("Error"));
        Assert.That(Payloads(node), Is.EqualTo(new[] { "3301" }));
        Assert.That(driver.Reports, Is.Empty);
        Commands(node).Clear();
        Receive(controller, node, "330203");
        Assert.That(SetHsb(driver, "0,1,1").Status.ToString(), Is.EqualTo("Error"));
        Assert.That(Payloads(node), Is.Empty);
        Assert.That(driver.Reports, Is.Empty);
    }

    [TestCase("")]
    [TestCase("0,1")]
    [TestCase("NaN,1,1")]
    [TestCase("0,1,Infinity")]
    [TestCase("1.1,1,1")]
    [TestCase("0,1,1,-1")]
    [TestCase("0,1,1,7621")]
    public void InvalidHsbDoesNotSendCommands(string value)
    {
        using var controller = new TestController();
        var node = AddLight(controller);
        var driver = new TestDriver(controller);
        Receive(controller, node, "33021C");
        Commands(node).Clear();
        Assert.That(SetHsb(driver, value).Status.ToString(), Is.EqualTo("Error"));
        Assert.That(Payloads(node), Is.Empty);
    }

    [TestCase("0,1,1", 0)]
    [TestCase("0,1,1,0.4", 1)]
    [TestCase("0,1,1,127", 127)]
    [TestCase("0,1,1,128", 130)]
    [TestCase("0,1,1,7620", 254)]
    public void TransitionIsRoundedUpToARepresentableDuration(string hsb, byte expected)
    {
        Assert.That(MIG.Interfaces.HomeAutomation.ZWaveColor.TryParse(hsb, out _, out _, out _, out byte duration), Is.True);
        Assert.That(duration, Is.EqualTo(expected));
    }
}
