using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MIG.Config;
using MIG.Interfaces.HomeAutomation;
using NUnit.Framework;
using ZigbeeNet.Hardware.ConBee;
using ZigBeeNet;
using ZigBeeNet.Serialization;
using ZigBeeNet.Transport;
using ZigBeeNet.ZCL.Clusters.General;
using ZigBeeNet.ZCL.Field;
using ZigBeeNet.ZDO.Field;

namespace MIG.HomeAutomation.Tests;

public class ZigBeeColorTests
{
    private sealed class Transport : ZigbeeDongleConBee, IZigBeeTransportTransmit
    {
        internal readonly BlockingCollection<ZigBeeApsFrame> Sent = new();
        internal Transport() : base(null) { }
        void IZigBeeTransportTransmit.SendCommand(ZigBeeApsFrame frame) => Sent.Add(frame);
    }

    private sealed class Driver : ZigBee
    {
        internal readonly ConcurrentDictionary<string, object> Events = new();
        internal readonly ConcurrentQueue<(string Path, object Value)> History = new();
        internal Driver(ZigBeeNetworkManager manager) : base(manager) { }
        protected override void OnInterfacePropertyChanged(string domain, string source, string description, string path, object value)
        {
            History.Enqueue((path, value));
            Events[path] = value;
        }
    }

    private Transport radio = null!;
    private ConBeeNetworkManager manager;
    private ZigBeeNode node;
    private Driver driver;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [SetUp]
    public void SetUp()
    {
        radio = new Transport();
        manager = new ConBeeNetworkManager(radio);
        node = new ZigBeeNode(manager, new IeeeAddress("0102030405060708"), 0x1234) {
            NodeDescriptor = new NodeDescriptor(0, 64, 0, false, 0, 1, 0, 64, false, 0)
        };
        foreach (byte id in new byte[] { 3, 1 })
        {
            var ep = new ZigBeeEndpoint(node, id) { ProfileId = 0x0104, DeviceId = 0x010D };
            ep.SetInputClusterIds(new List<ushort> { 6, 8, 768 });
            node.AddEndpoint(ep);
        }
        manager.UpdateNode(node);
        manager.NetworkState = ZigBeeNetworkState.ONLINE;
        driver = new Driver(manager);
        driver.GetModules().Add(new InterfaceModule { Address = node.IeeeAddress.ToString(), CustomData = new ZigBeeNodeData() });
    }

    private void Report(byte endpoint, string hex, ushort cluster = 768)
    {
        var reader = new DefaultDeserializer(Convert.FromHexString(hex));
        var reports = new List<AttributeReport>();
        while (!reader.IsEndOfStream())
        {
            var record = new AttributeReport();
            record.Deserialize(reader);
            reports.Add(record);
        }
        driver.ReceiveReport(node.IeeeAddress.ToString(), new ReportAttributesCommand { ClusterId = cluster,
            SourceAddress = node.GetEndpoint(endpoint).GetEndpointAddress(), Reports = reports }, node);
    }

    private Task<ResponseStatus> Command(string path) => Task.Run(() =>
        (ResponseStatus)driver.InterfaceControl(new MigInterfaceCommand($"HomeAutomation.ZigBee/{node.IeeeAddress}/{path}")));

    private void Exchange(byte endpoint, string expected, string response, ushort cluster = 768)
    {
        Assert.That(radio.Sent.TryTake(out var frame, Timeout), Is.True, expected);
        Assert.That(frame!.DestinationEndpoint, Is.EqualTo(endpoint));
        Assert.That(frame.Cluster, Is.EqualTo(cluster));
        Assert.That(Convert.ToHexString(frame.Payload[2..]), Does.StartWith(expected));
        manager.ReceiveCommand(new ZigBeeApsFrame { SourceAddress = node.NetworkAddress, SourceEndpoint = endpoint,
            DestinationEndpoint = 1, Profile = 0x0104, Cluster = cluster,
            Payload = Convert.FromHexString($"18{frame.Payload[1]:X2}{response}") });
    }

    private void ReplyLevel(byte endpoint, byte level)
    {
        Exchange(endpoint, "000000", "010000001001", 6);
        Exchange(endpoint, "000000", $"0100000020{level:X2}", 8);
    }

    private void ExpectEvent(string path, object expected)
    {
        Assert.That(() => driver.Events.TryGetValue(path, out var v) ? v : null,
            Is.EqualTo(expected).After(4000, 10), path);
    }

    [Test]
    public async Task KelvinCommandUsesMiredsAndPublishesActualReadbackOnly()
    {
        var request = Command("Control.ColorTemperature/4000/3");
        Exchange(3, "000A40", "010A40001910000B40002199000C400021F401");
        Exchange(3, "0AFA000400", "0B0A00"); // target = 250 mireds
        ReplyLevel(3, 127);
        Exchange(3, "000800", "01080000300207000021C800"); // actual = 200 mireds
        Assert.That((await request.WaitAsync(Timeout)).Status, Is.EqualTo(Status.Ok));
        Assert.That(driver.Events["Status.ColorTemperature.3"], Is.EqualTo(5000));
        Assert.That(driver.Events.ContainsKey("Status.ColorHsb.3"), Is.False, "White-only endpoint");
        Assert.That(driver.Events.ContainsKey("Status.Level"), Is.False);
        Assert.That(driver.Events["Status.Level.3"], Is.EqualTo(0.5));
        Assert.That((await Command("Control.ColorTemperature/1000/3")).Status, Is.EqualTo(Status.Error));
        Assert.That((await Command("Control.ColorTemperature/4000/242")).Status, Is.EqualTo(Status.Error));
        Assert.That(radio.Sent.Count, Is.Zero);
    }

    [TestCase("01080000300207000021FA00", true)]
    [TestCase("01080000300107000021FA00", false)]
    [TestCase("010800003002", false)]
    [TestCase("01080000300207000021C800", false)]
    public async Task ConfirmationNeedsFreshTemperatureInWhiteMode(string response, bool expected)
    {
        var ep = node.GetEndpoint(3);
        var color = new ZigBeeColor(ep);
        color.Apply(new (ushort,object)[] { (8,(byte)2), (7,(ushort)250) }, (_,_) => {});
        var pending = color.Read(ep.GetInputCluster(768), false, (_,_) => {}, 250);
        Exchange(3, "000800", response);
        Assert.That(await pending.WaitAsync(Timeout), Is.EqualTo(expected));
    }

    [Test]
    public async Task ImplicitTemperatureCommandSkipsRgbOnlyEndpointsAndRejectsFailedCommand()
    {
        var request = Command("Control.ColorTemperature/2700");
        Exchange(1, "000A40", "010A4000190800");
        Exchange(3, "000A40", "010A4000191000");
        Exchange(3, "0A72010400", "0B0A81");
        Assert.That((await request.WaitAsync(Timeout)).Status, Is.EqualTo(Status.Error));
        Assert.That(driver.Events.Keys, Has.None.StartsWith("Status.Color"));
        Assert.That(radio.Sent.Count, Is.Zero);
    }

    [Test]
    public async Task ConfigureReportingUsesTheColorClusterAndSurfacesPartialFailure()
    {
        var coordinator = new IeeeAddress("00212EFFFF0597A0");
        manager.UpdateNode(new ZigBeeNode(manager, coordinator, 0));
        var request = Command("Color.Reporting/3");
        Exchange(3, "000A40", "010A4000191000");
        Assert.That(radio.Sent.TryTake(out var table, Timeout), Is.True);
        Assert.That(table!.Cluster, Is.EqualTo(0x0033));
        // An existing Color Control binding for endpoint 3 to coordinator endpoint 1.
        manager.ReceiveCommand(new ZigBeeApsFrame { SourceAddress = node.NetworkAddress, SourceEndpoint = 0,
            DestinationEndpoint = 0, Profile = 0, Cluster = 0x8033, Payload = Convert.FromHexString(
                $"{table.Payload[0]:X2}00010001080706050403020103000303A09705FFFF2E210001") });
        Exchange(3, "060007002101002C010100", "0700");
        Exchange(3, "060008003001002C01", "078C000800");
        var result = await request.WaitAsync(Timeout);
        Assert.That(result.Status, Is.EqualTo(Status.Error));
        Assert.That(result.Message, Does.Contain("0x0008"));
        Assert.That(result.Message, Does.Not.Contain("0x0007"));
        Assert.That(radio.Sent.Count, Is.Zero);
    }

    [Test]
    public void SpontaneousReportsRespectModeAndKeepEndpointChannelsSeparate()
    {
        Report(1, "080030020000207F010020FE070021FA00");
        Assert.That(driver.Events["Status.ColorTemperature"], Is.EqualTo(4000));
        Assert.That(driver.Events.ContainsKey("Status.ColorHsb"), Is.False, "Brightness is still unknown");
        ReplyLevel(1, 254);
        ExpectEvent("Status.Level", 1d);
        Assert.That(() => driver.Events.ContainsKey("Status.ColorHsb"), Is.True.After(4000, 10));
        string white = (string)driver.Events["Status.ColorHsb"];
        Assert.That(white, Is.Not.EqualTo("0.5,1,1"), "Inactive hue/saturation must not replace the current white point");
        Assert.That(white, Does.EndWith(",1"));
        Report(1, "0700217201");
        Assert.That(driver.Events["Status.ColorHsb"], Is.Not.EqualTo(white));
        Report(1, "070021FA00");
        Report(3, "0000207F");
        Report(1, "0100207F"); // separate, unambiguous hue/saturation change
        Assert.That(driver.Events["Status.ColorHsb"], Is.EqualTo("0.5,0.5,1"));
        Assert.That(driver.Events.ContainsKey("Status.ColorHsb.3"), Is.False);
        Report(3, "010020FE");
        ReplyLevel(3, 254);
        ExpectEvent("Status.ColorHsb.3", "0.5,1,1");
        Report(3, "00001000", 6); // off, followed by remembered brightness
        Report(3, "0000207F", 8);
        Assert.That(driver.Events["Status.ColorHsb.3"], Is.EqualTo("0.5,1,1"));
        Assert.That(driver.Events["Status.Level.3"], Is.EqualTo(0d));
        Assert.That(driver.Events["Status.Level"], Is.EqualTo(1d));
        Report(3, "00002000");
        Assert.That(driver.Events["Status.ColorHsb.3"], Is.EqualTo("0,1,1"));
        Report(1, "070021FFFF");
        Assert.That(driver.Events["Status.ColorTemperature"], Is.EqualTo(4000));
        Report(3, "0300210070");
        Assert.That(driver.Events["Status.ColorHsb.3"], Is.EqualTo("0,1,1"));
        Report(3, "0400210050");
        Assert.That(driver.Events["Status.ColorHsb.3"], Is.Not.EqualTo("0,1,1"));
        Report(3, "00001001", 6);
        Assert.That(driver.Events["Status.Level.3"], Is.EqualTo(0.5));
        Assert.That((string)driver.Events["Status.ColorHsb.3"], Does.EndWith(",1"));
    }

    [Test]
    public async Task LevelCommandUsesReportedBrightnessAndPreservesChroma()
    {
        Report(1, "0000207F010020FE");
        ReplyLevel(1, 127);
        ExpectEvent("Status.ColorHsb", "0.5,1,0.5");
        var request = Command("Control.Level/100");
        Exchange(1, "04FE0400", "0B0400", 8);
        Assert.That((await request.WaitAsync(Timeout)).Status, Is.EqualTo(Status.Ok));
        Assert.That(driver.Events["Status.Level"], Is.EqualTo(1d));
        Assert.That(driver.Events["Status.ColorHsb"], Is.EqualTo("0.5,1,1"));
        ReplyLevel(1, 200); // lamp clamps the requested brightness
        ExpectEvent("Status.Level", 200 / 254d);
        ExpectEvent("Status.ColorHsb", FormattableString.Invariant($"0.5,1,{200 / 254d:R}"));
        Assert.That(radio.Sent.Count, Is.Zero);
    }

    [Test]
    public async Task WhiteAndRgbCommandsReadTheActualLevelInBothColorModes()
    {
        Report(1, "0A40191900080030000000207F010020FE");
        ReplyLevel(1, 254);
        ExpectEvent("Status.ColorHsb", "0.5,1,1");

        var white = Command("Control.ColorTemperature/4000");
        Exchange(1, "0AFA000400", "0B0A00");
        ReplyLevel(1, 127); // scene also changed the lamp's actual level
        Exchange(1, "000800", "01080000300207000021FA00");
        Assert.That((await white.WaitAsync(Timeout)).Status, Is.EqualTo(Status.Ok));
        ExpectEvent("Status.Level", 0.5);
        Assert.That(driver.Events["Status.ColorHsb"], Does.EndWith(",0.5").And.Not.EqualTo("0.5,1,0.5"));
        ExpectEvent("Status.ColorTemperature", 4000);

        var rgb = Command("Control.ColorHsb/0,1,1,0");
        Exchange(1, "04FE0000", "0B0400", 8);
        Exchange(1, "07", "0B0700");
        ReplyLevel(1, 254);
        Exchange(1, "000800", "010800003000000000200001000020FE");
        Assert.That((await rgb.WaitAsync(Timeout)).Status, Is.EqualTo(Status.Ok));
        ExpectEvent("Status.ColorHsb", "0,1,1");
        ExpectEvent("Status.Level", 1d);
        ExpectEvent("Status.ColorTemperature", 4000);
        Assert.That(radio.Sent.Count, Is.Zero);
    }

    [Test]
    public void ColdStartAndLateReadCannotTurnAnOffLightBackOn()
    {
        ((ZigBeeNodeData)driver.GetModules().Single().CustomData).Level = 0;
        Report(1, "0000207F010020FE");
        Assert.That(driver.Events.ContainsKey("Status.ColorHsb"), Is.False);
        Exchange(1, "000000", "010000001001", 6);
        Assert.That(radio.Sent.TryTake(out var read, Timeout), Is.True);
        Assert.That(read!.Cluster, Is.EqualTo(8));
        Report(1, "00001000", 6);
        Report(1, "0000207F", 8); // remembered level arrives before the older read response
        manager.ReceiveCommand(new ZigBeeApsFrame { SourceAddress = node.NetworkAddress, SourceEndpoint = 1,
            DestinationEndpoint = 1, Profile = 0x0104, Cluster = 8,
            Payload = Convert.FromHexString($"18{read.Payload[1]:X2}0100000020FE") });
        ExpectEvent("Status.Level", 0d);
        Assert.That(driver.Events.ContainsKey("Status.ColorHsb"), Is.False);
        Report(1, "00001001", 6);
        ExpectEvent("Status.Level", 0.5);
        Assert.That(driver.Events.ContainsKey("Status.ColorHsb"), Is.False);
    }

    [Test]
    public async Task RejectedOffDoesNotPublishAnExpectedLevel()
    {
        Report(1, "0000207F010020FE");
        ReplyLevel(1, 127);
        ExpectEvent("Status.Level", 0.5);
        var off = Command("Control.Off");
        Exchange(1, "00", "0B0081", 6);
        Assert.That((await off.WaitAsync(Timeout)).Status, Is.EqualTo(Status.Error));
        Assert.That(driver.Events["Status.Level"], Is.EqualTo(0.5));
    }

    [Test]
    public void DeviceReportBeforeAcknowledgementWinsOverPrediction()
    {
        var state = new ZigBeeColor(node.GetEndpoint(1));
        var events = new Dictionary<string,object>();
        void Publish(string key, object value) => events[key] = value;
        state.ObserveLevel(6, true, Publish);
        state.ObserveLevel(8, (byte)127, Publish);
        var revision = state.BeginControl(ZigBee.Commands.Control_Level, out int power, out int level);
        state.ObserveLevel(8, (byte)180, Publish);
        state.PublishExpected(revision, power, level, ZigBee.Commands.Control_Level, 1, null, Publish);
        Assert.That(events["Status.Level"], Is.EqualTo(180 / 254d));
    }

    [Test]
    public void ConsecutiveAcknowledgedTogglesRestoreTheLastLevelBeforeReadback()
    {
        var state = new ZigBeeColor(node.GetEndpoint(1));
        var levels = new List<double>();
        void Publish(string path, object value)
        {
            if (path == "Status.Level") levels.Add((double)value);
        }
        state.ObserveLevel(6, true, Publish);
        state.ObserveLevel(8, (byte)178, Publish);
        for (int toggle = 0; toggle < 2; toggle++)
        {
            var revision = state.BeginControl(ZigBee.Commands.Control_Toggle, out int power, out int level);
            state.PublishExpected(revision, power, level, ZigBee.Commands.Control_Toggle, null, null, Publish);
        }
        Assert.That(levels, Is.EqualTo(new[] { 178 / 254d, 0d, 178 / 254d }));
    }

    [TestCase("010000210400", "12")] // fade in progress, intermediate level ~7%
    [TestCase("010086", "00")]       // optional attribute unsupported, initially still at zero
    public async Task ToggleConfirmsTheFinalLevelWithoutAnUnsolicitedLevelReport(string remaining, string intermediate)
    {
        Report(1, "0000207F010020FE");
        ReplyLevel(1, 178);
        ExpectEvent("Status.Level", 178 / 254d);
        // Start from a confirmed OFF with remembered brightness, as reported by the lamp.
        Report(1, "00001000", 6);
        Assert.That(driver.Events["Status.Level"], Is.EqualTo(0d));
        var on = Command("Control.Toggle");
        Exchange(1, "02", "0B0200", 6);
        Assert.That((await on.WaitAsync(Timeout)).Status, Is.EqualTo(Status.Ok));
        Assert.That(driver.Events["Status.Level"], Is.EqualTo(178 / 254d));
        Exchange(1, "000000", "010000001001", 6);
        Exchange(1, "0000000100", "0100000020" + intermediate + remaining, 8);
        Exchange(1, "000000", "010000001001", 6);
        Assert.That(driver.Events["Status.Level"], Is.EqualTo(178 / 254d), "An in-progress fade is not the final brightness.");
        if (remaining == "010086")
        {
            Exchange(1, "0000000100", "0100000020A0010086", 8);
            Exchange(1, "000000", "010000001001", 6);
        }
        Exchange(1, "0000000100", "0100000020A0" + (remaining == "010086" ? remaining : "010000210000"), 8);
        ExpectEvent("Status.Level", 160 / 254d);
        string retained = FormattableString.Invariant($"0.5,1,{178 / 254d:R}");
        Assert.That(driver.History.Where(e => e.Path == "Status.ColorHsb").Select(e => e.Value), Is.EqualTo(new[] { retained }));

        Report(1, "00002012", 8); // a delayed intermediate sample after the final confirmation
        Report(1, "00002012", 8);
        Report(1, "00002012", 8);
        ReplyLevel(1, 160);
        ExpectEvent("Status.Level", 160 / 254d);
        Assert.That(driver.History.Where(e => e.Path == "Status.ColorHsb").Select(e => e.Value), Is.EqualTo(new[] { retained }));
        Report(1, "0000207F", 8); // independently confirmed physical dimming
        ReplyLevel(1, 127);
        ExpectEvent("Status.ColorHsb", "0.5,1,0.5");
    }

    [TestCase("Control.Level/0")]
    [TestCase("Control.ColorHsb/0,1,0,0.4")]
    public async Task ExplicitZeroSurvivesRememberedCurrentLevelBeforeOffReport(string command)
    {
        Report(1, "0000207F010020FE");
        ReplyLevel(1, 127);
        ExpectEvent("Status.ColorHsb", "0.5,1,0.5");
        bool rgb = command.StartsWith("Control.ColorHsb");
        var request = Command(command);
        Exchange(1, "04000400", "0B0400", 8);
        if (rgb) Exchange(1, "07", "0B0700");
        Assert.That((await request.WaitAsync(Timeout)).Status, Is.EqualTo(Status.Ok));
        if (!rgb) ExpectEvent("Status.ColorHsb", "0.5,1,0");
        Report(1, "0000207F", 8);
        Report(1, "00001000", 6);
        Exchange(1, "000000", "010000001000", 6);
        if (rgb) Exchange(1, "000800", "010800003000000000200001000020FE");
        ExpectEvent("Status.ColorHsb", rgb ? "0,1,0" : "0.5,1,0");
        Assert.That(driver.History.Where(e => e.Path == "Status.ColorHsb").Select(e => e.Value),
            Is.EqualTo(new[] { "0.5,1,0.5", rgb ? "0,1,0" : "0.5,1,0" }));
    }

    [Test]
    public void FirstReadAfterUnconfirmedPowerTransitionEstablishesItsBaseline()
    {
        var state = new ZigBeeColor(node.GetEndpoint(1));
        var colors = new List<string>();
        void Publish(string key, object value) { if (key == "Status.ColorHsb") colors.Add((string)value); }
        state.ObserveLevel(6, true, Publish);
        state.ObserveLevel(8, (byte)127, Publish);
        state.Apply(new (ushort,object)[] { (0, (byte)127), (1, (byte)254) }, Publish);
        int revision = state.BeginControl(ZigBee.Commands.Control_On, out _, out _);
        state.ObserveLevel(8, (byte)20, Publish);
        state.EndControl(revision); // No valid CurrentLevel was available in the confirmation window.
        state.ObserveLevel(8, (byte)160, Publish, fromRead: true);
        Assert.That(colors, Is.EqualTo(new[] { "0.5,1,0.5" }));
        state.ObserveLevel(8, (byte)254, Publish, fromRead: true);
        Assert.That(colors, Is.EqualTo(new[] { "0.5,1,0.5", "0.5,1,1" }));
    }

    [Test]
    public async Task OffAndOnPreserveAnExplicitZeroColorBrightness()
    {
        Report(1, "0000207F010020FE");
        ReplyLevel(1, 127);
        ExpectEvent("Status.ColorHsb", "0.5,1,0.5");

        var off = Command("Control.Off");
        Exchange(1, "00", "0B0000", 6);
        Assert.That((await off.WaitAsync(Timeout)).Status, Is.EqualTo(Status.Ok));
        ExpectEvent("Status.Level", 0d);
        Report(1, "00001000", 6);
        Report(1, "00002001", 8);
        Exchange(1, "000000", "010000001000", 6);
        Assert.That(driver.History.Count(e => e.Path == "Status.ColorHsb"), Is.EqualTo(1));

        var zero = Command("Control.Level/0");
        Exchange(1, "04000400", "0B0400", 8);
        Assert.That((await zero.WaitAsync(Timeout)).Status, Is.EqualTo(Status.Ok));
        ExpectEvent("Status.ColorHsb", "0.5,1,0");
        Exchange(1, "000000", "010000001000", 6);

        var on = Command("Control.On");
        Exchange(1, "01", "0B0100", 6);
        Assert.That((await on.WaitAsync(Timeout)).Status, Is.EqualTo(Status.Ok));
        ExpectEvent("Status.Level", 0.5);
        Exchange(1, "000000", "010000001001", 6);
        Exchange(1, "0000000100", "0100000020FE010000210000", 8);
        ExpectEvent("Status.Level", 1d); // Wait for the settled read, distinct from the prediction.
        Assert.That(driver.History.Count(e => e.Path == "Status.ColorHsb"), Is.EqualTo(2));

        // The lamp is already at full brightness, so this HSB command sends only chroma.
        var rgb = Command("Control.ColorHsb/0,1,1,0");
        Exchange(1, "07", "0B0700");
        ReplyLevel(1, 254);
        Exchange(1, "000800", "010800003000000000200001000020FE");
        Assert.That((await rgb.WaitAsync(Timeout)).Status, Is.EqualTo(Status.Ok));
        ExpectEvent("Status.ColorHsb", "0,1,1");
    }

    [Test]
    public async Task ColorOnlyEndpointReadsBackChromaAfterExplicitHsb()
    {
        var ep = new ZigBeeEndpoint(node, 1) { ProfileId = 0x0104, DeviceId = 0x010D };
        ep.SetInputClusterIds(new List<ushort> { 768 });
        node.AddEndpoint(ep);
        var rgb = Command("Control.ColorHsb/0,1,0.5,0");
        Exchange(1, "07", "0B0700");
        Exchange(1, "000800", "010800003000000000200001000020FE");
        Assert.That((await rgb.WaitAsync(Timeout)).Status, Is.EqualTo(Status.Ok));
        ExpectEvent("Status.ColorHsb", "0,1,0.5");
    }
}
