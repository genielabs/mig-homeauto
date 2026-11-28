using System;
using System.Collections.Generic;
using MIG.Interfaces.HomeAutomation;
using NUnit.Framework;
using ZigbeeNet.Hardware.ConBee;
using ZigBeeNet;
using ZigBeeNet.Transport;

namespace MIG.HomeAutomation.Tests;

public class ZigBeeIasResponseTests
{
    private sealed class Radio : ZigbeeDongleConBee, IZigBeeTransportTransmit
    {
        internal Radio() : base(null) { }
        internal IZigBeeTransportReceive Receiver = null!;
        internal readonly List<ZigBeeApsFrame> Sent = new();
        void IZigBeeTransportTransmit.SetZigBeeTransportReceive(IZigBeeTransportReceive receiver) => Receiver = receiver;
        void IZigBeeTransportTransmit.SendCommand(ZigBeeApsFrame frame) => Sent.Add(frame);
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
