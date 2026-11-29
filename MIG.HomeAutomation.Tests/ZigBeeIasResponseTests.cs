using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using MIG.Config;
using MIG.Interfaces.HomeAutomation;
using NUnit.Framework;
using ZigbeeNet.Hardware.ConBee;
using ZigBeeNet;
using ZigBeeNet.Transport;
using ZigBeeNet.ZCL.Clusters;

namespace MIG.HomeAutomation.Tests;

public class ZigBeeIasResponseTests
{
    private sealed class Driver : ZigBee
    {
        public Driver(ZigBeeNetworkManager manager) : base(manager) { }
        public readonly BlockingCollection<(string, object)> Levels = new();
        public readonly BlockingCollection<(string, object)> Alarms = new();
        protected override void OnInterfacePropertyChanged(string domain, string source, string description, string path, object value)
        {
            if (path == "Status.Level") Levels.Add((source, value));
            if (path == "Sensor.Flood" || path == "Sensor.DoorWindow" || path == "Sensor.Alarm") Alarms.Add((path, value));
        }
    }

    private sealed class Radio : ZigbeeDongleConBee, IZigBeeTransportTransmit
    {
        internal Radio() : base(null) { }
        internal IZigBeeTransportReceive Receiver = null!;
        internal readonly List<ZigBeeApsFrame> Sent = new();
        void IZigBeeTransportTransmit.SetZigBeeTransportReceive(IZigBeeTransportReceive receiver) => Receiver = receiver;
        void IZigBeeTransportTransmit.SendCommand(ZigBeeApsFrame frame) => Sent.Add(frame);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void CapturedZoneNotificationsReachTheModule(bool declared)
    {
        var radio = new Radio();
        Driver driver = null!;
        var manager = new ConBeeNetworkManager(radio, (address, value) => driver.ReportZoneStatus(address, value));
        driver = new Driver(manager);
        manager.AddCommandListener(new ZigBeeCommandListener(driver));
        const string address = "00158D0008838181";
        driver.GetModules().Add(new InterfaceModule { Address = address, CustomData = new ZigBeeNodeData {
            ManufacturerName = "LUMI", ModelIdentifier = "lumi.sensor_wleak.aq1"
        } });
        var node = new ZigBeeNode(manager, new IeeeAddress(address), 0x2BF0);
        var ep = new ZigBeeEndpoint(node, 1) { ProfileId = 0x0104 };
        var clusters = new List<ushort> { 0, 1, 3 };
        if (declared) clusters.Add(0x0500);
        ep.SetInputClusterIds(clusters);
        if (declared) ep.GetInputCluster(0x0500).GetAttribute(ZclIasZoneCluster.ATTR_ZONETYPE).UpdateValue((ushort)0x0015);
        node.AddEndpoint(ep);
        node.SetNodeState(ZigBeeNodeState.ONLINE);
        manager.UpdateNode(node);
        manager.NetworkState = ZigBeeNetworkState.ONLINE;

        void Receive(string hex, byte sourceEndpoint = 1) => radio.Receiver.ReceiveCommand(new ZigBeeApsFrame {
            Profile = 0x0104, Cluster = 0x0500, SourceAddress = node.NetworkAddress, SourceEndpoint = sourceEndpoint,
            DestinationAddress = 0, DestinationEndpoint = 1, AddressMode = ZigBeeNwkAddressMode.Device,
            Payload = Convert.FromHexString(hex)
        });
        if (!declared)
        {
            Receive("190700010000FF0000", 2); // Unknown endpoint
            Receive("190700010000FF"); // Incomplete notification
            Assert.That(driver.Levels.Count, Is.Zero);
        }
        foreach (var (hex, expected) in new[] { ("190700010000FF0000", 1), ("190500000000FF0000", 0) })
        {
            Receive(hex);
            Assert.That(driver.Alarms.TryTake(out var alarm, 2000), Is.True);
            Assert.That(alarm, Is.EqualTo((declared ? "Sensor.DoorWindow" : "Sensor.Flood", expected)));
            if (declared)
            {
                Assert.That(driver.Levels.TryTake(out var level, 2000), Is.True);
                Assert.That(level, Is.EqualTo((address, expected)));
            }
            else Assert.That(driver.Levels, Is.Empty);
        }
        Assert.That(ep.GetInputClusterIds(), Is.EquivalentTo(clusters));
        Assert.That(radio.Sent, Is.Empty);
        if (!declared)
        {
            Receive("090700010000FF0000"); // Same alarm requesting a Default Response
            Assert.That(radio.Sent, Has.Count.EqualTo(1));
            Assert.That(radio.Sent[0].Payload, Is.EqualTo(Convert.FromHexString("10070B0000")));
        }
    }

    [TestCase(true, 35, "090100350000006432", "10010B0000")]
    [TestCase(false, 2, "09170035000000C832", "10170B0000")]
    [TestCase(true, 35, "19170035000000C832", null)] // Disable Default Response
    [TestCase(true, 35, "0917010D001510", null)] // Zone Enroll Request has its own response
    [TestCase(true, 35, "18170B0000", null)] // never answer a default response
    [TestCase(true, 35, "09170035000000C832", null, 0xFFFF)]
    [TestCase(true, 35, "09170035000000C832", null, 0, true)]
    public void AnswersOnlyRequestedUnicastZoneNotifications(bool conBee, byte endpoint, string incoming,
        string? expected, int destination = 0, bool group = false)
    {
        var radio = new Radio();
        ZigBeeNetworkManager manager = conBee ? new ConBeeNetworkManager(radio) :
            new ZigBeeNetworkManager(new ZigBeeIasTransport(radio));
        var node = new ZigBeeNode(manager, new IeeeAddress("000D6F0000000102"), 0x2345);
        var ep = new ZigBeeEndpoint(node, endpoint) { ProfileId = 0x0104 };
        ep.SetInputClusterIds(new List<ushort> { 0x0500 });
        node.AddEndpoint(ep);
        node.SetNodeState(ZigBeeNodeState.ONLINE);
        manager.UpdateNode(node);
        manager.NetworkState = ZigBeeNetworkState.ONLINE;
        radio.Receiver.ReceiveCommand(new ZigBeeApsFrame {
            Profile = 0x0104, Cluster = 0x0500, SourceAddress = node.NetworkAddress, SourceEndpoint = endpoint,
            DestinationAddress = (ushort)destination, DestinationEndpoint = 1, Payload = Convert.FromHexString(incoming),
            AddressMode = group ? ZigBeeNwkAddressMode.Group : ZigBeeNwkAddressMode.Device
        });
        if (expected == null)
        {
            Assert.That(radio.Sent, Is.Empty);
            return;
        }
        Assert.That(radio.Sent, Has.Count.EqualTo(1));
        var response = radio.Sent[0];
        Assert.That(response.Payload, Is.EqualTo(Convert.FromHexString(expected)));
        Assert.That(response.DestinationAddress, Is.EqualTo(node.NetworkAddress));
        Assert.That(response.DestinationEndpoint, Is.EqualTo(endpoint));
        Assert.That(response.SourceEndpoint, Is.EqualTo(1));
        Assert.That(response.Cluster, Is.EqualTo(0x0500));
        Assert.That(response.Profile, Is.EqualTo(0x0104));
    }
}
