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

    private void ReportLevel(byte endpoint, byte level)
    {
        Report(endpoint, "00001001", 6);
        Report(endpoint, $"000020{level:X2}", 8);
    }

    private void ExpectEvent(string path, object expected)
    {
        Assert.That(() => driver.Events.TryGetValue(path, out var v) ? v : null,
            Is.EqualTo(expected).After(4000, 10), path);
    }

    [Test]
    public async Task KelvinUsesKnownLimitsAndAcceptsCorrectionsWithoutARead()
    {
        Report(3, "0A401910000B402199000C4021F401");
        Assert.That((await Command("Control.ColorTemperature/4000/3").WaitAsync(Timeout)).Status, Is.EqualTo(Status.Ok));
        Assert.That(driver.Events["Status.ColorTemperature.3"], Is.EqualTo(4000));
        Report(3, "08003002070021C800");
        Exchange(3, "0AFA000400", "0B0A00");
        Assert.That(driver.Events["Status.ColorTemperature.3"], Is.EqualTo(5000));
        Assert.That(driver.Events.ContainsKey("Status.ColorHsb.3"), Is.False);
        Assert.That((await Command("Control.ColorTemperature/1000/3")).Status, Is.EqualTo(Status.Error));
        Assert.That((await Command("Control.ColorTemperature/4000/242")).Status, Is.EqualTo(Status.Error));
        Assert.That(radio.Sent.TryTake(out _, 550), Is.False);
    }

    [Test]
    public async Task ImplicitTemperatureSkipsRgbOnlyEndpointAndUsesDescriptorWithoutQuery()
    {
        Report(1, "0A40190800");
        Assert.That((await Command("Control.ColorTemperature/2700").WaitAsync(Timeout)).Status, Is.EqualTo(Status.Ok));
        Exchange(3, "0A72010400", "0B0A81");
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
        ReportLevel(1, 254);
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
        ReportLevel(3, 254);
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
        ReportLevel(1, 127);
        ExpectEvent("Status.ColorHsb", "0.5,1,0.5");
        var request = Command("Control.Level/100");
        Exchange(1, "04FE0400", "0B0400", 8);
        Assert.That((await request.WaitAsync(Timeout)).Status, Is.EqualTo(Status.Ok));
        Assert.That(driver.Events["Status.Level"], Is.EqualTo(1d));
        Assert.That(driver.Events["Status.ColorHsb"], Is.EqualTo("0.5,1,1"));
        ReportLevel(1, 200); // lamp clamps the requested brightness
        ExpectEvent("Status.Level", 200 / 254d);
        ExpectEvent("Status.ColorHsb", FormattableString.Invariant($"0.5,1,{200 / 254d:R}"));
        Assert.That(radio.Sent.Count, Is.Zero);
    }

    [Test]
    public async Task ColorAndLevelAreBothSubmittedBeforeAnyAck()
    {
        ReportLevel(1, 127);
        Assert.That((await Command("Control.ColorHsb/0,1,1,0").WaitAsync(Timeout)).Status, Is.EqualTo(Status.Ok));
        Assert.That(driver.Events["Status.ColorHsb"], Is.EqualTo("0,1,1"));
        Assert.That(driver.Events["Status.Level"], Is.EqualTo(1d));
        Assert.That(() => radio.Sent.Count, Is.EqualTo(2).After(1500, 10));
        Report(1, "0000207F010020FE");
        Exchange(1, "04FE0000", "0B0400", 8);
        Exchange(1, "07", "0B0700");
        Assert.That(radio.Sent.TryTake(out _, 550), Is.False);
        Assert.That(driver.Events["Status.ColorHsb"], Is.EqualTo("0.5,1,1"));
    }

    [Test]
    public async Task ExplicitReadCannotOverwriteNewerPowerCommand()
    {
        var read = Command("Basic.Get");
        Assert.That(radio.Sent.TryTake(out var frame, Timeout), Is.True);
        Assert.That(frame!.Cluster, Is.EqualTo(6));
        Assert.That((await Command("Control.Off").WaitAsync(Timeout)).Status, Is.EqualTo(Status.Ok));
        Assert.That(driver.Events["Status.Level"], Is.EqualTo(0d));
        manager.ReceiveCommand(new ZigBeeApsFrame { SourceAddress = node.NetworkAddress, SourceEndpoint = 1,
            DestinationEndpoint = 1, Profile = 0x0104, Cluster = 6,
            Payload = Convert.FromHexString($"18{frame.Payload[1]:X2}010000001001") });
        Exchange(1, "00", "0B0000", 6);
        Exchange(1, "000800", "010800003000000000200001000020FE");
        await read.WaitAsync(Timeout);
        Assert.That(driver.Events["Status.Level"], Is.EqualTo(0d));
    }

    [Test]
    public async Task TwoTogglesRestoreBrightnessWhileFirstAckIsMissing()
    {
        ReportLevel(1, 127);
        Report(1, "0000207F010020FE");
        Assert.That((await Command("Control.Toggle").WaitAsync(Timeout)).Status, Is.EqualTo(Status.Ok));
        Assert.That(driver.Events["Status.Level"], Is.EqualTo(0d));
        Assert.That((await Command("Control.Toggle").WaitAsync(Timeout)).Status, Is.EqualTo(Status.Ok));
        Assert.That(driver.Events["Status.Level"], Is.EqualTo(0.5));
        Assert.That(driver.Events["Status.ColorHsb"], Is.EqualTo("0.5,1,0.5"));
        Exchange(1, "02", "0B0281", 6);
        Exchange(1, "02", "0B0200", 6);
        Assert.That(radio.Sent.TryTake(out _, 900), Is.False);
        Assert.That(driver.Events["Status.Level"], Is.EqualTo(0.5));
    }

    [TestCase("Control.Level/0")]
    [TestCase("Control.ColorHsb/0,1,0,0.4")]
    public async Task ExplicitZeroSurvivesRememberedLevelAndPowerCycle(string command)
    {
        ReportLevel(1, 127);
        Report(1, "00002000010020FE");
        Assert.That((await Command(command).WaitAsync(Timeout)).Status, Is.EqualTo(Status.Ok));
        Exchange(1, "04000400", "0B0400", 8);
        if (command.StartsWith("Control.ColorHsb")) Exchange(1, "07", "0B0700");
        Report(1, "0000207F", 8);
        Report(1, "00001000", 6);
        Assert.That(driver.Events["Status.Level"], Is.EqualTo(0d));
        Assert.That(driver.Events["Status.ColorHsb"], Is.EqualTo("0,1,0"));
        await Command("Control.On").WaitAsync(Timeout);
        Exchange(1, "01", "0B0100", 6);
        Assert.That(driver.Events["Status.Level"], Is.EqualTo(0.5));
        Assert.That(driver.Events["Status.ColorHsb"], Is.EqualTo("0,1,0"));
        Assert.That(radio.Sent.Count, Is.Zero);
    }

    [Test]
    public async Task SilentFirstNodeDoesNotBlockAnotherLight()
    {
        var other = new ZigBeeNode(manager, new IeeeAddress("0102030405060709"), 0x1235) {
            NodeDescriptor = node.NodeDescriptor
        };
        var ep = new ZigBeeEndpoint(other, 2) { ProfileId = 0x0104, DeviceId = 0x010D };
        ep.SetInputClusterIds(new List<ushort> { 6, 8, 768 });
        other.AddEndpoint(ep);
        manager.UpdateNode(other);
        var data = new ZigBeeNodeData();
        driver.GetModules().Add(new InterfaceModule { Address = other.IeeeAddress.ToString(), CustomData = data });
        await Command("Control.On").WaitAsync(Timeout);
        Assert.That(radio.Sent.TryTake(out var first, Timeout), Is.True);
        Assert.That(first!.DestinationEndpoint, Is.EqualTo(1));
        var second = Task.Run(() => (ResponseStatus)driver.InterfaceControl(new MigInterfaceCommand(
            $"HomeAutomation.ZigBee/{other.IeeeAddress}/Control.Level/50")));
        Assert.That((await second.WaitAsync(TimeSpan.FromSeconds(2))).Status, Is.EqualTo(Status.Ok));
        Assert.That(data.Level, Is.EqualTo(0.5));
        Assert.That(radio.Sent.TryTake(out var frame, 2000), Is.True);
        Assert.That(frame!.DestinationEndpoint, Is.EqualTo(2));
        Assert.That(frame.Cluster, Is.EqualTo(8));
    }

    [Test]
    public async Task RapidLevelsPublishInOrderWithoutWaitingForResponses()
    {
        foreach (int percent in new[] { 10, 40, 90, 30 })
        {
            Assert.That((await Command($"Control.Level/{percent}").WaitAsync(Timeout)).Status, Is.EqualTo(Status.Ok));
            Assert.That(driver.Events["Status.Level"], Is.EqualTo(percent / 100d));
        }
        foreach (string value in new[] { "19", "66", "E5", "4C" })
            Exchange(1, "04" + value, "0B0400", 8);
        Assert.That(radio.Sent.TryTake(out _, 550), Is.False);
        Assert.That(driver.Events["Status.Level"], Is.EqualTo(0.3));
    }

    [TestCase("Control.ColorHsb/0,1,1,-1")]
    [TestCase("Control.Level/101")]
    [TestCase("Control.ColorHsb/0,2,1")]
    public async Task InvalidInputDoesNotPublishOrTransmit(string path)
    {
        Assert.That((await Command(path)).Status, Is.EqualTo(Status.Error));
        Assert.That(driver.History, Is.Empty);
        Assert.That(radio.Sent.Count, Is.Zero);
    }

    [Test]
    public async Task ColorOnlyEndpointPublishesChromaWithoutLevelCommand()
    {
        var ep = new ZigBeeEndpoint(node, 1) { ProfileId = 0x0104, DeviceId = 0x010D };
        ep.SetInputClusterIds(new List<ushort> { 768 });
        node.AddEndpoint(ep);
        var rgb = Command("Control.ColorHsb/0,1,0.5,0");
        Exchange(1, "07", "0B0700");
        Assert.That(radio.Sent.Count, Is.Zero);
        Assert.That((await rgb.WaitAsync(Timeout)).Status, Is.EqualTo(Status.Ok));
        ExpectEvent("Status.ColorHsb", "0,1,0.5");
    }
}
