using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Xml.Serialization;
using System.Threading.Tasks;
using MIG.Interfaces.HomeAutomation;
using MIG.Interfaces.HomeAutomation.Commons;
using NUnit.Framework;
using ZigbeeNet.Hardware.ConBee;
using ZigBeeNet;
using ZigBeeNet.Transport;
using ZigBeeNet.ZDO.Field;

namespace MIG.HomeAutomation.Tests;

public class ZigBeeDeviceRecognitionTests
{
    private static ZigBeeNode Node(ZigBeeNetworkManager manager) => new(manager, new IeeeAddress("0102030405060708"), 0x1234)
    {
        NodeDescriptor = new NodeDescriptor(0, 64, 0, false, 0, 1, 0, 64, false, 0)
    };

    private static ZigBeeEndpoint Endpoint(ZigBeeNode node, byte id, int profile, int device, params ushort[] inputs)
    {
        var endpoint = new ZigBeeEndpoint(node, id) { ProfileId = (ushort)profile, DeviceId = (ushort)device };
        endpoint.SetInputClusterIds(inputs.ToList());
        node.AddEndpoint(endpoint);
        return endpoint;
    }

    // Representative HA and Light Link descriptors, including the ones seen on the Pi.
    [TestCase(0x0104, 0x010A, "6,2820,1794", -1, ModuleTypes.Switch, null)]
    [TestCase(0x0104, 0x0051, "6,8,2820", -1, ModuleTypes.Switch, null)]
    [TestCase(0x0104, 0x0053, "2820,1794", -1, ModuleTypes.Sensor, null)]
    [TestCase(0x0104, 0x0302, "1,1026,1029", -1, ModuleTypes.Sensor, null)]
    [TestCase(0x0104, 0x0101, "6,8", -1, ModuleTypes.Dimmer, null)]
    [TestCase(0xC05E, 0x0000, "6,8", -1, ModuleTypes.Light, null)]
    [TestCase(0xC05E, 0x0010, "6,8", -1, ModuleTypes.Switch, null)]
    [TestCase(0xC05E, 0x0110, "6,8", -1, ModuleTypes.Dimmer, null)]
    [TestCase(0xC05E, 0x0220, "6,8,768", -1, ModuleTypes.Dimmer, "ColorTemperature")]
    [TestCase(0xC05E, 0x0210, "6,8,768", -1, ModuleTypes.Color, "ColorAndTemperature")]
    [TestCase(0x0104, 0x010D, "6,8,768", 16, ModuleTypes.Dimmer, "ColorTemperature")]
    [TestCase(0x0104, 0x010D, "6,8,768", 25, ModuleTypes.Color, "ColorAndTemperature")]
    [TestCase(0x0104, 0x0102, "6,8,768", 0, ModuleTypes.Dimmer, "None")]
    [TestCase(0x0104, 0xFE01, "6,8,768", 8, ModuleTypes.Color, "Color")]
    [TestCase(0x0104, 0xFE01, "6,8,768", -1, ModuleTypes.Dimmer, "Unknown")]
    [TestCase(0x0104, 0xFE01, "6,2820", -1, ModuleTypes.Switch, null)]
    [TestCase(0x0104, 0xFE01, "8,1030", -1, ModuleTypes.Sensor, null)]
    [TestCase(0x0104, 0x0006, "1,3", -1, ModuleTypes.Generic, null)]
    public void UsesTheProfileInputClustersAndColorBitmap(int profile, int device, string inputs, int bitmap,
        ModuleTypes expected, string support)
    {
        var node = Node(new ConBeeNetworkManager(new ZigbeeDongleConBee(null)));
        var ep = Endpoint(node, 1, profile, device, inputs.Split(',').Select(ushort.Parse).ToArray());
        ep.SetOutputClusterIds(new List<ushort> { 6, 8, 768 });
        Assert.That(ZigBeeDeviceRecognition.Classify(ep, bitmap < 0 ? null : (ushort?)bitmap, out var mode), Is.EqualTo(expected));
        Assert.That(mode, Is.EqualTo(support));
    }

    private sealed class Transport : ZigbeeDongleConBee, IZigBeeTransportTransmit
    {
        internal readonly BlockingCollection<ZigBeeApsFrame> Sent = new();
        internal Transport() : base(null) { }
        void IZigBeeTransportTransmit.SendCommand(ZigBeeApsFrame frame) => Sent.Add(frame);
    }

    private sealed class Driver : ZigBee
    {
        internal readonly Dictionary<string, object> Events = new();
        protected override void OnInterfacePropertyChanged(string domain, string source, string description, string path, object value)
            => Events[path] = value;
    }

    [Test]
    public async Task RediscoveryRefinesAutomaticTypesAndPreservesLegacyAssignments()
    {
        var manager = new ConBeeNetworkManager(new ZigbeeDongleConBee(null));
        var initial = Node(manager);
        Endpoint(initial, 1, 0x0104, 0x010A, 6, 0x0B04);
        var updated = Node(manager);
        Endpoint(updated, 1, 0x0104, 0x0101, 6, 8);
        var driver = new Driver();
        var data = new ZigBeeNodeData();
        await driver.QueryNodeData(initial, data);
        Assert.That(data.Type, Is.EqualTo(ModuleTypes.Switch));
        await driver.QueryNodeData(updated, data);
        Assert.That(data.Type, Is.EqualTo(ModuleTypes.Dimmer));
        data.Type = ModuleTypes.Light;
        await driver.QueryNodeData(updated, data);
        Assert.That(data.Type, Is.EqualTo(ModuleTypes.Light));
        Assert.That(data.TypeDetectedAutomatically, Is.False);

        var serializer = new XmlSerializer(typeof(ZigBeeNodeData));
        using var reader = new StringReader("<ZigBeeNodeData><Type>Sensor</Type></ZigBeeNodeData>");
        var legacy = (ZigBeeNodeData)serializer.Deserialize(reader)!;
        await driver.QueryNodeData(initial, legacy);
        Assert.That(legacy.DetectedType, Is.EqualTo(ModuleTypes.Switch));
        Assert.That(legacy.Type, Is.EqualTo(ModuleTypes.Sensor));
    }

    [Test]
    public async Task DiscoveryPublishesSupportedCommandOutputsAndClearsObsoleteOnes()
    {
        var manager = new ConBeeNetworkManager(new ZigbeeDongleConBee(null));
        var node = Node(manager);
        var endpoint = Endpoint(node, 1, 0x0104, 0x0006, 1);
        endpoint.SetOutputClusterIds(new List<ushort> { 5, 6, 8, 768 });
        var driver = new Driver();
        var data = new ZigBeeNodeData();
        await driver.QueryNodeData(node, data, false);
        const string key = "ZigBeeNode.Endpoints.0.CommandClusters";
        Assert.That(driver.Events[key].ToString()!.Split(','), Is.EquivalentTo(new[] { "5", "6", "8" }));
        var updated = Node(manager);
        Endpoint(updated, 1, 0x0104, 0x0006, 1);
        await driver.QueryNodeData(updated, data, false);
        Assert.That(driver.Events[key], Is.EqualTo(""));
    }

    [TestCase(false, ModuleTypes.Generic, ModuleTypes.Dimmer)]
    [TestCase(true, ModuleTypes.Sensor, ModuleTypes.Sensor)]
    public async Task DiscoveryReadsColorCapabilitiesOnTheCorrectEndpointAndPreservesAssignedTypes(
        bool reverseOrder, ModuleTypes saved, ModuleTypes expected)
    {
        var radio = new Transport();
        var manager = new ConBeeNetworkManager(radio);
        var node = Node(manager);
        if (!reverseOrder) Endpoint(node, 1, 0x0104, 0x0053, 0x0B04);
        Endpoint(node, 3, 0xC05E, 0x0210, 6, 8, 768);
        if (reverseOrder) Endpoint(node, 1, 0x0104, 0x0053, 0x0B04);
        Endpoint(node, 242, 0xA1E0, 0, 8);
        manager.UpdateNode(node);
        manager.NetworkState = ZigBeeNetworkState.ONLINE;
        var driver = new Driver();
        var data = new ZigBeeNodeData { Type = saved };
        var task = driver.QueryNodeData(node, data);
        var timeout = TimeSpan.FromSeconds(5);
        Assert.That(radio.Sent.TryTake(out var read, timeout), Is.True);
        Assert.That(read!.DestinationEndpoint, Is.EqualTo(3));
        Assert.That(read.Cluster, Is.EqualTo(0x0300));
        Assert.That(Convert.ToHexString(read.Payload[2..]), Is.EqualTo("000A400B400C400800000001000300040007000040"));
        manager.ReceiveCommand(new ZigBeeApsFrame {
            SourceAddress = node.NetworkAddress, SourceEndpoint = 3, DestinationEndpoint = 1, Profile = 0xC05E,
            Cluster = 0x0300, Payload = Convert.FromHexString($"18{read.Payload[1]:X2}010A4000191000")
        });
        Assert.That(await task.WaitAsync(timeout), Is.True);
        Assert.That(data.Type, Is.EqualTo(expected));
        Assert.That(data.DetectedType, Is.EqualTo(ModuleTypes.Dimmer));
        Assert.That(driver.Events["ZigBeeNode.DetectedType"], Is.EqualTo("Dimmer"));
        var idField = driver.Events.Single(e => e.Key.EndsWith(".ID") && Equals(e.Value, (byte)3)).Key;
        Assert.That(driver.Events[idField.Replace(".ID", ".ColorSupport")], Is.EqualTo("ColorTemperature"));
        Assert.That(radio.Sent.Count, Is.Zero);
    }
}
