using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Xml.Serialization;
using System.Threading.Tasks;
using MIG.Config;
using MIG.Interfaces.HomeAutomation;
using MIG.Interfaces.HomeAutomation.Commons;
using NUnit.Framework;
using ZigbeeNet.Hardware.ConBee;
using ZigBeeNet;
using ZigBeeNet.Transport;
using ZigBeeNet.ZCL.Clusters;
using ZigBeeNet.ZCL.Clusters.IasZone;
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
    [TestCase(0x0104, 0x0006, "1,3", -1, ModuleTypes.Remote, null)]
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

    [TestCase(false, ModuleTypes.Remote)]
    [TestCase(true, ModuleTypes.Sensor)]
    public void ExistingPhilipsDimmerUsesControllerEndpointAndPreservesAssignedType(bool manual, ModuleTypes expected)
    {
        var node = Node(new ConBeeNetworkManager(new ZigbeeDongleConBee(null)));
        // Simple descriptors captured from both RWL021 remotes.
        Endpoint(node, 2, 0x0104, 0x000C, 0, 1, 3, 15, 0xFC00).SetOutputClusterIds(new List<ushort> { 25 });
        Endpoint(node, 1, 0xC05E, 0x0830, 0).SetOutputClusterIds(new List<ushort> { 0, 3, 4, 5, 6, 8 });
        var driver = new Driver();
        var data = new ZigBeeNodeData { Type = ModuleTypes.Sensor, DetectedType = ModuleTypes.Sensor,
            TypeDetectedAutomatically = !manual, ManufacturerName = "Vendor", ModelIdentifier = "Remote" };
        driver.GetModules().Add(new InterfaceModule { Address = node.IeeeAddress.ToString(), CustomData = data });
        driver.AddNode(node);
        Assert.That(data.DetectedType, Is.EqualTo(ModuleTypes.Remote));
        Assert.That(data.Type, Is.EqualTo(expected));
    }

    [TestCase(0x0830, false, ModuleTypes.Generic)]
    [TestCase(0x0840, true, ModuleTypes.Generic)]
    [TestCase(0x0850, true, ModuleTypes.Generic)]
    [TestCase(0x0830, true, ModuleTypes.Remote)]
    public void RemoteRequiresAControllerDescriptorAndAnOutgoingCommand(int device, bool output, ModuleTypes expected)
    {
        var node = Node(new ConBeeNetworkManager(new ZigbeeDongleConBee(null)));
        var ep = Endpoint(node, 1, 0xC05E, device, 0);
        ep.SetOutputClusterIds(output ? new List<ushort> { 6 } : new List<ushort> { 25 });
        Assert.That(ZigBeeDeviceRecognition.Classify(ep, null, out _), Is.EqualTo(expected));
    }

    [TestCase(0x010A, 6, ModuleTypes.Switch)]
    [TestCase(0x0402, 0x0500, ModuleTypes.Sensor)]
    public async Task RemoteEndpointDoesNotReplacePrimaryFunction(int device, int cluster, ModuleTypes expected)
    {
        var node = Node(new ConBeeNetworkManager(new ZigbeeDongleConBee(null)));
        Endpoint(node, 1, 0xC05E, 0x0830, 0).SetOutputClusterIds(new List<ushort> { 6 });
        Endpoint(node, 2, 0x0104, device, (ushort)cluster);
        var data = new ZigBeeNodeData();
        await new Driver().QueryNodeData(node, data, false);
        Assert.That(data.Type, Is.EqualTo(expected));
    }

    private sealed class Driver : ZigBee
    {
        internal readonly Dictionary<string, object> Events = new();
        internal int ModuleChanges;
        protected override void OnInterfaceModulesChanged(string domain) => ModuleChanges++;
        protected override void OnInterfacePropertyChanged(string domain, string source, string description, string path, object value)
            => Events[path] = value;
    }

    [TestCase(0x0015, ModuleTypes.DoorWindow)]
    [TestCase(0x000D, ModuleTypes.Sensor)]
    [TestCase(0x002A, ModuleTypes.Sensor)]
    public async Task IasZoneRefinesTheDefaultSensorType(int zoneType, ModuleTypes expected)
    {
        var node = Node(new ConBeeNetworkManager(new ZigbeeDongleConBee(null)));
        Endpoint(node, 1, 0x0104, 0x0302, 0x0402);
        var zone = Endpoint(node, 3, 0x0104, 0x0402, 0x0500);
        zone.GetInputCluster(0x0500).GetAttribute(ZclIasZoneCluster.ATTR_ZONETYPE).UpdateValue((ushort)zoneType);
        var data = new ZigBeeNodeData();
        var driver = new Driver();
        await driver.QueryNodeData(node, data, false);
        Assert.That(data.Type, Is.EqualTo(expected));
        Assert.That(data.TypeDetectedAutomatically, Is.True);
        Endpoint(node, 4, 0x0104, 0x010A, 6);
        await driver.QueryNodeData(node, data, false);
        Assert.That(data.Type, Is.EqualTo(ModuleTypes.Switch));
    }

    [TestCase(false, ModuleTypes.DoorWindow)]
    [TestCase(true, ModuleTypes.Sensor)]
    public async Task LateContactTypePreservesManualChoice(bool manual, ModuleTypes expected)
    {
        var node = Node(new ConBeeNetworkManager(new ZigbeeDongleConBee(null)));
        var ep = Endpoint(node, 1, 0x0104, 0x0402, 0x0500);
        var driver = new Driver();
        var data = new ZigBeeNodeData { Type = manual ? ModuleTypes.Sensor : ModuleTypes.Generic };
        var address = node.IeeeAddress.ToString();
        driver.GetModules().Add(new InterfaceModule { Address = address, CustomData = data });
        await driver.QueryNodeData(node, data, false);
        Assert.That(data.Type, Is.EqualTo(ModuleTypes.Sensor));
        var enrollment = new ZoneEnrollRequestCommand { SourceAddress = ep.GetEndpointAddress(), ZoneType = 0x0015 };
        driver.ReceiveReport(address, enrollment, node);
        driver.ReceiveReport(address, enrollment, node);
        Assert.That(data.DetectedType, Is.EqualTo(ModuleTypes.DoorWindow));
        Assert.That(driver.Events["ZigBeeNode.DetectedType"], Is.EqualTo("DoorWindow"));
        Assert.That(data.Type, Is.EqualTo(expected));
        Assert.That(data.TypeDetectedAutomatically, Is.EqualTo(!manual));
        Assert.That(driver.ModuleChanges, Is.EqualTo(1));
    }

    [Test]
    public void PreviouslyIncludedAutomaticSensorUsesItsCachedContactTypeOnStartup()
    {
        var node = Node(new ConBeeNetworkManager(new ZigbeeDongleConBee(null)));
        var ep = Endpoint(node, 1, 0x0104, 0x0402, 0x0500);
        ep.GetInputCluster(0x0500).GetAttribute(ZclIasZoneCluster.ATTR_ZONETYPE).UpdateValue((ushort)0x0015);
        var data = new ZigBeeNodeData { Type = ModuleTypes.Sensor, DetectedType = ModuleTypes.Sensor,
            TypeDetectedAutomatically = true, ManufacturerName = "Vendor", ModelIdentifier = "Contact" };
        var driver = new Driver();
        driver.GetModules().Add(new InterfaceModule { Address = node.IeeeAddress.ToString(), CustomData = data });
        driver.AddNode(node);
        Assert.That(data.Type, Is.EqualTo(ModuleTypes.DoorWindow));
        Assert.That(driver.ModuleChanges, Is.EqualTo(1));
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
