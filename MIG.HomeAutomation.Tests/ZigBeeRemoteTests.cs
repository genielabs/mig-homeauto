using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using MIG.Interfaces.HomeAutomation;
using NUnit.Framework;
using ZigBeeNet;
using ZigBeeNet.Transport;
using ZigBeeNet.ZCL.Clusters.LevelControl;
using ZigbeeNet.Hardware.ConBee;

namespace MIG.HomeAutomation.Tests;

public class ZigBeeRemoteTests
{
    private const string Remote = "00178801087005A3";

    private sealed class Driver : ZigBee
    {
        public readonly BlockingCollection<(string Source, string Path, object Value)> Events = new();
        public Driver(ZigBeeNetworkManager manager) : base(manager) { }

        protected override void OnInterfacePropertyChanged(string domain, string source, string description, string path, object value)
            => Events.Add((source, path, value));
    }

    [TestCase(0x0000, 0x0013, 0x01, 0xFFFD)] // ZDO device announcement
    [TestCase(0x0104, 0x0008, 0x18, 0x3BAC)] // attribute report
    [TestCase(0x0104, 0x0006, 0x05, 0x3BAC)] // manufacturer-specific
    [TestCase(0x0104, 0x0006, 0x01, 0x0000)] // coordinator unicast
    [TestCase(0x0104, 0x0005, 0x01, 0x3BAC)] // Scenes command other than Recall
    [TestCase(0x0104, 0x0005, 0x09, 0x3BAC)] // server-to-client Scenes command
    public void EndpointZeroIsPreservedForUnrelatedTraffic(int profile, int cluster, int control, int destination)
    {
        var manager = new ConBeeNetworkManager(new ZigbeeDongleConBee(null));
        var frame = new ZigBeeApsFrame { Profile = (ushort)profile, Cluster = (ushort)cluster, DestinationAddress = (ushort)destination,
            DestinationEndpoint = 0, Payload = new byte[] { (byte)control, 2, 1 } };
        ((IZigBeeTransportReceive)manager).ReceiveCommand(frame);
        Assert.That(frame.DestinationEndpoint, Is.Zero);
    }

    private static (ConBeeNetworkManager Manager, Driver Driver) CreateReceiver()
    {
        var manager = new ConBeeNetworkManager(new ZigbeeDongleConBee(null));
        var driver = new Driver(manager);
        var remote = new ZigBeeNode(manager, new IeeeAddress(Remote), 0x062F);
        var endpoint = new ZigBeeEndpoint(remote, 1);
        endpoint.SetOutputClusterIds(new List<ushort> { 0x0005, 0x0006, 0x0008 });
        remote.AddEndpoint(endpoint);
        remote.SetNodeState(ZigBeeNodeState.ONLINE);
        manager.UpdateNode(remote);
        manager.AddCommandListener(new ZigBeeCommandListener(driver));
        manager.NetworkState = ZigBeeNetworkState.ONLINE;
        return (manager, driver);
    }

    private static void ExpectAction(ConBeeNetworkManager manager, Driver driver, ushort cluster,
        string payload, string action, bool group = true)
    {
        var frame = new ZigBeeApsFrame
        {
            Profile = 0x0104, Cluster = cluster, SourceAddress = 0x062F, SourceEndpoint = 1,
            DestinationAddress = group ? (ushort)0x3BAC : (ushort)0,
            DestinationEndpoint = group ? (byte)0 : (byte)1, Payload = Convert.FromHexString(payload)
        };
        ((IZigBeeTransportReceive)manager).ReceiveCommand(frame);
        Assert.That(driver.Events.TryTake(out var received, TimeSpan.FromSeconds(2)), Is.True, payload);
        Assert.That(received, Is.EqualTo((Remote, "Receiver.Action", (object)action)), payload);
    }

    [Test]
    public void Rwl021GroupCommandsProduceOneActionPerCapturedFrame()
    {
        var (manager, driver) = CreateReceiver();

        // ZCL payloads from the eight RWL021 gestures, in capture order. The ConBee
        // delivered each to group 0x3BAC with destination endpoint zero.
        var capture = new (ushort Cluster, string Payload, string Action)[]
        {
            (6, "010201", "On"),
            (8, "010302001E0900", "BrightnessUp"),
            (8, "010402011E0900", "BrightnessDown"),
            (6, "0105400000", "Off"),
            (6, "010601", "On"),
            (8, "010702001E0900", "BrightnessUp"),
            (8, "01080200380900", "BrightnessUp"),
            (8, "01090200380900", "BrightnessUp"),
            (8, "010A0200380900", "BrightnessUp"),
            (8, "010B0200380900", "BrightnessUp"),
            (8, "010C03", "BrightnessStop"),
            (8, "010D02011E0900", "BrightnessDown"),
            (8, "010E0201380900", "BrightnessDown"),
            (8, "010F0201380900", "BrightnessDown"),
            (8, "01100201380900", "BrightnessDown"),
            (8, "01110201380900", "BrightnessDown"),
            (8, "011203", "BrightnessStop"),
            (6, "0113400000", "Off"),
        };
        foreach (var (cluster, payload, action) in capture)
            ExpectAction(manager, driver, cluster, payload, action);
        Assert.That(driver.Events.Count, Is.Zero);
    }

    [TestCase(6, "011402", "Toggle")]
    [TestCase(8, "011501001E", "BrightnessMoveUp")]
    [TestCase(8, "011601011E", "BrightnessMoveDown")]
    [TestCase(8, "011705001E", "BrightnessMoveUp")]
    [TestCase(8, "011805011E", "BrightnessMoveDown")]
    [TestCase(8, "011906001E0900", "BrightnessUp")]
    [TestCase(8, "011A06011E0900", "BrightnessDown")]
    [TestCase(8, "011B07", "BrightnessStop")]
    [TestCase(5, "011C05AC3B07", "RecallScene/15276/7")] // group 0x3BAC, no transition time
    [TestCase(5, "011D05000000FFFF", "RecallScene/0/0")] // transition time present
    public void StandardCommandsProduceActionsForGroupAndUnicast(int cluster, string payload, string action)
    {
        var (manager, driver) = CreateReceiver();
        ExpectAction(manager, driver, (ushort)cluster, payload, action);
        ExpectAction(manager, driver, (ushort)cluster, payload, action, group: false);
        Assert.That(driver.Events.Count, Is.Zero);
    }

    [Test]
    public void ReservedLevelDirectionsDoNotProduceRemoteActions()
    {
        var (_, driver) = CreateReceiver();
        driver.ReceiveReport(Remote, new MoveCommand { MoveMode = 2 });
        driver.ReceiveReport(Remote, new MoveWithOnOffCommand { MoveMode = 255 });
        driver.ReceiveReport(Remote, new StepCommand { StepMode = 2 });
        driver.ReceiveReport(Remote, new StepWithOnOffCommand { StepMode = 255 });
        Assert.That(driver.Events.Count, Is.Zero);
    }
}
