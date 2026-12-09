using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using MIG.Config;
using MIG.Interfaces.HomeAutomation;
using MIG.Interfaces.HomeAutomation.Commons;
using NUnit.Framework;
using ZigbeeNet.Hardware.ConBee;
using ZigBeeNet;
using ZigBeeNet.Serialization;
using ZigBeeNet.Transport;
using ZigBeeNet.ZCL.Clusters.General;
using ZigBeeNet.ZCL.Field;
using ZigBeeNet.ZDO.Field;

namespace MIG.HomeAutomation.Tests;

public class ZigBeeThermostatTests
{
    private sealed class Radio : ZigbeeDongleConBee, IZigBeeTransportTransmit
    {
        internal readonly BlockingCollection<ZigBeeApsFrame> Frames = new();
        internal Radio() : base(null) { }
        void IZigBeeTransportTransmit.SendCommand(ZigBeeApsFrame frame) => Frames.Add(frame);
    }

    private sealed class Driver : ZigBee
    {
        internal readonly ConcurrentDictionary<string, object> Values = new();
        internal Driver(ZigBeeNetworkManager manager) : base(manager) { }
        protected override void OnInterfacePropertyChanged(string domain, string source, string description, string property, object value)
            => Values[property] = value;
    }

    private Radio radio = null!;
    private ConBeeNetworkManager manager = null!;
    private ZigBeeNode node = null!;
    private Driver driver = null!;
    private ZigBeeNodeData data = null!;
    private const string Snapshot = "00000012001C0029001E000800";

    [SetUp]
    public void SetUp()
    {
        radio = new Radio();
        manager = new ConBeeNetworkManager(radio);
        node = new ZigBeeNode(manager, new IeeeAddress("0102030405060708"), 0x1234) {
            NodeDescriptor = new NodeDescriptor(0, 64, 0, false, 0, 1, 0, 64, false, 0)
        };
        foreach (byte id in new byte[] { 7, 2 })
        {
            var ep = new ZigBeeEndpoint(node, id) { ProfileId = 0x0104, DeviceId = 0x0301 };
            ep.SetInputClusterIds(new List<ushort> { 0x0201 });
            node.AddEndpoint(ep);
        }
        manager.UpdateNode(node);
        manager.NetworkState = ZigBeeNetworkState.ONLINE;
        driver = new Driver(manager);
        data = new ZigBeeNodeData();
        driver.GetModules().Add(new InterfaceModule { Address = node.IeeeAddress.ToString(), CustomData = data });
    }

    private Task<ResponseStatus> Command(string path) => Task.Run(() =>
        (ResponseStatus)driver.InterfaceControl(new MigInterfaceCommand($"HomeAutomation.ZigBee/{node.IeeeAddress}/{path}")));

    private ZigBeeApsFrame Next(string expected, byte endpoint = 2)
    {
        Assert.That(radio.Frames.TryTake(out var frame, 4000), Is.True, expected);
        Assert.That(frame!.Cluster, Is.EqualTo(0x0201));
        Assert.That(frame.DestinationEndpoint, Is.EqualTo(endpoint));
        Assert.That(Convert.ToHexString(frame.Payload[2..]), Is.EqualTo(expected));
        return frame;
    }

    private void Answer(ZigBeeApsFrame frame, string response) => manager.ReceiveCommand(new ZigBeeApsFrame {
        SourceAddress = node.NetworkAddress, SourceEndpoint = frame.DestinationEndpoint, DestinationEndpoint = 1,
        Profile = 0x0104, Cluster = 0x0201, Payload = Convert.FromHexString($"18{frame.Payload[1]:X2}{response}")
    });

    private void Report(byte ep, string hex)
    {
        var report = new AttributeReport();
        report.Deserialize(new DefaultDeserializer(Convert.FromHexString(hex)));
        driver.ReceiveReport(node.IeeeAddress.ToString(),
            new ReportAttributesCommand { ClusterId = 0x0201, SourceAddress = node.GetEndpoint(ep).GetEndpointAddress(),
                Reports = new List<AttributeReport> { report } }, node);
    }

    [Test]
    public async Task DiscoverySelectsThermostatAndPublishesWidgetFieldsPerEndpoint()
    {
        var discover = driver.QueryNodeData(node, data, false);
        foreach (var ep in node.GetEndpoints())
        {
            var frame = Next(Snapshot, (byte)ep.EndpointId);
            Answer(frame, "010000002952FE1200002966081C000030042900001908001E0086080086");
        }
        await discover.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(data.Type, Is.EqualTo(ModuleTypes.Thermostat));
        Assert.That(driver.Values["Sensor.Temperature"], Is.EqualTo(-4.30));
        Assert.That(driver.Values["Thermostat.SetPoint.Heating"], Is.EqualTo(21.50));
        Assert.That(driver.Values["Thermostat.Mode"], Is.EqualTo("Heat"));
        Assert.That(driver.Values["Thermostat.OperatingState"], Is.EqualTo("Heating"));
        Report(7, "1200294006");
        Assert.That(driver.Values["Thermostat.SetPoint.Heating.7"], Is.EqualTo(16));
        Assert.That(driver.Values["Thermostat.SetPoint.Heating"], Is.EqualTo(21.50));
    }

    [TestCase("Thermostat.ModeSet/Heat", "021C003004", "Thermostat.Mode", "Heat")]
    [TestCase("Thermostat.ModeSet/Off", "021C003000", "Thermostat.Mode", "Off")]
    public async Task ModeWritesUseWidgetValues(string path, string write, string field, string expected)
    {
        var pending = Command(path);
        Assert.That((await pending.WaitAsync(TimeSpan.FromSeconds(2))).Status, Is.EqualTo(Status.Ok));
        Assert.That(driver.Values[field], Is.EqualTo(expected));
        Answer(Next(write), "0400");
        Assert.That(radio.Frames.TryTake(out _, 150), Is.False);
    }

    [Test]
    public async Task SetpointWritesSignedHundredthsAndAcceptsRoundedReport()
    {
        var pending = Command("Thermostat.SetPointSet/Heating/21.75");
        Assert.That((await pending.WaitAsync(TimeSpan.FromSeconds(2))).Status, Is.EqualTo(Status.Ok));
        Assert.That(driver.Values["Thermostat.SetPoint.Heating"], Is.EqualTo(21.75));
        Report(2, "1200296608");
        Answer(Next("021200297F08"), "0400");
        Assert.That(radio.Frames.TryTake(out _, 150), Is.False);
        Assert.That((await pending).Status, Is.EqualTo(Status.Ok));
        Assert.That(driver.Values["Thermostat.SetPoint.Heating"], Is.EqualTo(21.5));
    }

    [Test]
    public async Task NewerReportWinsOverInFlightSetpointRead()
    {
        var pending = Command("Thermostat.SetPointGet/Heating");
        var read = Next("001200");
        Report(2, "1200299808");
        Answer(read, "01120000296608");
        Assert.That((await pending).Status, Is.EqualTo(Status.Ok));
        Assert.That(driver.Values["Thermostat.SetPoint.Heating"], Is.EqualTo(22));
    }

    [Test]
    public async Task ModeGetDoesNotImplyHeatingIsActive()
    {
        var pending = Command("Thermostat.ModeGet");
        Answer(Next("001C00"), "011C00003004");
        Assert.That((await pending).Status, Is.EqualTo(Status.Ok));
        Assert.That(driver.Values["Thermostat.Mode"], Is.EqualTo("Heat"));
        Assert.That(driver.Values.ContainsKey("Thermostat.OperatingState"), Is.False);
        Report(2, "1E003000");
        Assert.That(driver.Values["Thermostat.OperatingState"], Is.EqualTo("Idle"));
    }

    [Test]
    public void RemembersObservedControllableModesIndependentlyForEachEndpoint()
    {
        Report(2, "1C003004");
        Report(2, "1C003000");
        Report(7, "1C003001");
        Report(2, "1C003003");
        Assert.That(driver.Values["ZigBeeNode.Thermostat.Mode.Heat"], Is.EqualTo("1"));
        Assert.That(driver.Values["ZigBeeNode.Thermostat.Mode.Off"], Is.EqualTo("1"));
        Assert.That(driver.Values["ZigBeeNode.Thermostat.Mode.Auto.7"], Is.EqualTo("1"));
        Assert.That(driver.Values.ContainsKey("ZigBeeNode.Thermostat.Mode.Auto"), Is.False);
        Assert.That(driver.Values.ContainsKey("ZigBeeNode.Thermostat.Mode.Cool"), Is.False);
    }

    [Test]
    public async Task ReadOnlyHeatingSetpointRemainsVisibleAsAReading()
    {
        Report(2, "1200296608");
        var pending = Command("Thermostat.SetPointSet/Heating/21.75");
        Answer(Next("021200297F08"), "04881200");
        Assert.That((await pending).Status, Is.EqualTo(Status.Ok));
        Assert.That(() => driver.Values.TryGetValue("ZigBeeNode.Thermostat.HeatingSetPointWritable", out var v) ? v : null,
            Is.EqualTo("0").After(2000, 10));
        Assert.That(driver.Values["Thermostat.SetPoint.Heating"], Is.EqualTo(21.5));
    }

    [Test]
    public async Task RejectedWriteRestoresLastReportedMode()
    {
        Report(2, "1C003004");
        var pending = Command("Thermostat.ModeSet/Auto");
        Answer(Next("021C003001"), "04871C00");
        Assert.That((await pending).Status, Is.EqualTo(Status.Ok));
        Assert.That(() => driver.Values.TryGetValue("ZigBeeNode.Thermostat.Mode.Auto", out var v) ? v : null,
            Is.EqualTo("0").After(2000, 10));
        Assert.That(driver.Values["ZigBeeNode.Thermostat.Mode.Heat"], Is.EqualTo("1"));
        Assert.That(driver.Values["Thermostat.Mode"], Is.EqualTo("Heat"));
    }

    [TestCase("Thermostat.ModeSet/HeatEconomy")]
    [TestCase("Thermostat.SetPointSet/Heating/NaN")]
    [TestCase("Thermostat.SetPointSet/Heating/400")]
    [TestCase("Thermostat.SetPointSet/Cooling/20")]
    public async Task InvalidCommandsDoNotTransmit(string path)
    {
        Assert.That((await Command(path)).Status, Is.EqualTo(Status.Error));
        Assert.That(radio.Frames.Count, Is.Zero);
    }

    [Test]
    public async Task OperatingStateUsesHeatingDemandWhenRunningAttributesAreUnsupported()
    {
        var pending = Command("Thermostat.OperatingStateGet");
        Answer(Next("0029001E000800"), "012900861E00860800002050");
        Assert.That((await pending).Status, Is.EqualTo(Status.Ok));
        Assert.That(driver.Values["Thermostat.OperatingState"], Is.EqualTo("Heating"));
        Report(2, "08002000");
        Assert.That(driver.Values["Thermostat.OperatingState"], Is.EqualTo("Idle"));
        Report(2, "2900190100");
        Report(2, "08002000");
        Assert.That(driver.Values["Thermostat.OperatingState"], Is.EqualTo("Heating"));
        Report(2, "2900190000");
        Assert.That(driver.Values["Thermostat.OperatingState"], Is.EqualTo("Idle"));
    }

    [Test]
    public async Task UnavailableReadAndInvalidTemperatureDoNotInventValues()
    {
        Report(2, "0000290080");
        var pending = Command("Basic.Get");
        Answer(Next(Snapshot), "010000002900801200861C00862900861E0086080086");
        Assert.That((await pending).Status, Is.EqualTo(Status.Error));
        Assert.That(driver.Values, Is.Empty);
    }
}
