using System;
using ZigBeeNet;
using ZigBeeNet.Security;
using ZigBeeNet.Transport;
using ZigBeeNet.ZCL;
using ZigBeeNet.ZCL.Clusters;
using ZigBeeNet.ZCL.Clusters.General;
using ZigBeeNet.ZCL.Clusters.IasZone;
using ZigBeeNet.ZDO.Command;

namespace MIG.Interfaces.HomeAutomation
{
    // ZigBeeNet 1.5 discards DisableDefaultResponse before notifying command
    // listeners. Inspect it at the APS boundary, shared by all radio drivers.
    internal sealed class ZigBeeIasTransport : IZigBeeTransportTransmit, IZigBeeTransportReceive
    {
        private readonly IZigBeeTransportTransmit radio;
        private readonly Action<ZigBeeEndpoint, ushort> reportZoneStatus;
        private IZigBeeTransportReceive receiver;
        private ZigBeeNetworkManager manager;

        internal ZigBeeIasTransport(IZigBeeTransportTransmit radio, Action<ZigBeeEndpoint, ushort> reportZoneStatus = null)
        {
            this.radio = radio;
            this.reportZoneStatus = reportZoneStatus;
        }

        public void SetZigBeeTransportReceive(IZigBeeTransportReceive receiver)
        {
            this.receiver = receiver;
            manager = (ZigBeeNetworkManager)receiver;
            radio.SetZigBeeTransportReceive(this);
        }

        public void ReceiveCommand(ZigBeeApsFrame frame)
        {
            var payload = frame.Payload;
            if (frame.Profile != 0x0104 || frame.Cluster != ZclIasZoneCluster.CLUSTER_ID ||
                frame.DestinationEndpoint != 1 || frame.DestinationAddress != manager.LocalNwkAddress ||
                frame.AddressMode == ZigBeeNwkAddressMode.Group || frame.GroupAddress != 0 ||
                manager.NetworkState != ZigBeeNetworkState.ONLINE || payload == null || payload.Length < 6 ||
                (payload[0] != 0x09 && payload[0] != 0x19) || payload[2] != ZoneStatusChangeNotificationCommand.COMMAND_ID)
            {
                receiver.ReceiveCommand(frame);
                return;
            }

            var endpoint = manager.GetNode(frame.SourceAddress)?.GetEndpoint(frame.SourceEndpoint);
            var cluster = endpoint?.GetInputCluster(frame.Cluster);
            // ZigBeeNet drops IAS notifications from endpoints that omit IAS Zone from their descriptor.
            if (endpoint != null && cluster == null && reportZoneStatus != null && payload.Length == 9)
            {
                reportZoneStatus(endpoint, (ushort)(payload[3] | payload[4] << 8));
                if (payload[0] == 0x09)
                    cluster = endpoint.GetClusterClass(frame.Cluster);
            }
            else
            {
                receiver.ReceiveCommand(frame);
            }
            if (payload[0] == 0x09)
                cluster?.SendDefaultResponse(payload[1], payload[2], ZclStatus.SUCCESS);
        }

        public void SendCommand(ZigBeeApsFrame frame)
        {
            // The 1.5 serializer leaves this flag clear even on a Default Response.
            var payload = frame.Payload;
            // ZigBeeNet 1.5 serializes every Unbind destination as IEEE + endpoint.
            // A group uses only the first two little-endian address bytes.
            if (frame.Profile == 0 && frame.Cluster == UnbindRequest.CLUSTER_ID && frame.DestinationEndpoint == 0 &&
                payload?.Length == 22 && payload[12] == 1)
            {
                System.Array.Resize(ref payload, 15);
                frame.Payload = payload;
            }
            if (frame.Profile == 0x0104 && frame.Cluster == ZclIasZoneCluster.CLUSTER_ID &&
                payload?.Length == 5 && payload[0] == 0 && payload[2] == DefaultResponse.COMMAND_ID)
                payload[0] |= 0x10;
            radio.SendCommand(frame);
        }

        public void SetTransportState(ZigBeeTransportState state) => receiver.SetTransportState(state);
        public void NodeStatusUpdate(ZigBeeNodeStatus status, ushort address, IeeeAddress ieee) =>
            receiver.NodeStatusUpdate(status, address, ieee);
        public ZigBeeStatus Initialize() => radio.Initialize();
        public ZigBeeStatus Startup(bool reinitialize) => radio.Startup(reinitialize);
        public void Shutdown() => radio.Shutdown();
        public string VersionString { get => radio.VersionString; set => radio.VersionString = value; }
        public IeeeAddress IeeeAddress { get => radio.IeeeAddress; set => radio.IeeeAddress = value; }
        public ushort NwkAddress { get => radio.NwkAddress; set => radio.NwkAddress = value; }
        public ZigBeeChannel ZigBeeChannel => radio.ZigBeeChannel;
        public ushort PanID => radio.PanID;
        public ExtendedPanId ExtendedPanId => radio.ExtendedPanId;
        public ZigBeeKey ZigBeeNetworkKey => radio.ZigBeeNetworkKey;
        public ZigBeeKey TcLinkKey => radio.TcLinkKey;
        public ZigBeeStatus SetZigBeeChannel(ZigBeeChannel channel) => radio.SetZigBeeChannel(channel);
        public ZigBeeStatus SetZigBeePanId(ushort panId) => radio.SetZigBeePanId(panId);
        public ZigBeeStatus SetZigBeeExtendedPanId(ExtendedPanId panId) => radio.SetZigBeeExtendedPanId(panId);
        public ZigBeeStatus SetZigBeeNetworkKey(ZigBeeKey key) => radio.SetZigBeeNetworkKey(key);
        public ZigBeeStatus SetTcLinkKey(ZigBeeKey key) => radio.SetTcLinkKey(key);
        public void UpdateTransportConfig(TransportConfig config) => radio.UpdateTransportConfig(config);
    }
}
