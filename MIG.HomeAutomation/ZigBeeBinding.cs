using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using ZigBeeNet;
using ZigBeeNet.ZCL;
using ZigBeeNet.ZCL.Clusters;
using ZigBeeNet.ZCL.Clusters.General;
using ZigBeeNet.ZDO;
using ZigBeeNet.ZDO.Command;
using ZigBeeNet.ZDO.Field;

namespace MIG.Interfaces.HomeAutomation
{
    internal sealed class ZigBeeBindingList : ResponseStatus
    {
        public string Coordinator { get; }
        public Entry[] Entries { get; }
        public string VerifiedAt { get; } = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        internal ZigBeeBindingList(IeeeAddress coordinator, List<BindingTable> entries) : base(Status.Ok, "")
        {
            Coordinator = coordinator.ToString();
            Entries = entries.Select(b => new Entry(b)).ToArray();
        }

        internal sealed class Entry
        {
            public string Source { get; }
            public byte SourceEndpoint { get; }
            public ushort Cluster { get; }
            public byte DestinationMode { get; }
            public string Destination { get; }
            public byte? DestinationEndpoint { get; }
            public ushort? DestinationGroup { get; }

            internal Entry(BindingTable b)
            {
                Source = b.SrcAddr.ToString();
                SourceEndpoint = b.SrcEndpoint;
                Cluster = b.ClusterId;
                DestinationMode = b.DstAddrMode;
                if (DestinationMode == 3)
                {
                    Destination = b.DstAddr.ToString();
                    DestinationEndpoint = b.DstNodeEndpoint;
                }
                else if (DestinationMode == 1) DestinationGroup = b.DstGroupAddr;
            }
        }
    }

    internal class ZigBeeBinding : ResponseStatus
    {
        // ZigBeeNet sends application-cluster traffic from local endpoint 1.
        public byte CoordinatorEndpoint => 1;
        public string Coordinator { get; }
        public byte Endpoint { get; }
        public ushort Cluster { get; }
        public ushort Attribute => ReportingAttribute(Cluster);
        internal static ushort ReportingAttribute(ushort clusterId) => clusterId == ZclElectricalMeasurementCluster.CLUSTER_ID
            ? ZclElectricalMeasurementCluster.ATTR_ACTIVEPOWER : clusterId == ZclPowerConfigurationCluster.CLUSTER_ID
            ? ZclPowerConfigurationCluster.ATTR_BATTERYPERCENTAGEREMAINING : (ushort)0;
        public bool Bound { get; private set; }
        public string VerifiedAt { get; internal set; }
        public string Outcome { get; private set; }
        public string Reporting { get; private set; } = "Unknown";
        public ushort? MinimumInterval { get; private set; }
        public ushort? MaximumInterval { get; private set; }
        public object ReportableChange { get; private set; }

        private readonly ZigBeeNode node;
        private readonly ZclCluster cluster;
        private readonly IeeeAddress coordinator;

        private readonly bool commandBinding;

        internal ZigBeeBinding(ZigBeeNode node, byte endpoint, ushort clusterId, IeeeAddress coordinator, bool fromOutput = false)
            : base(Status.Ok, "")
        {
            this.node = node;
            this.coordinator = coordinator;
            Coordinator = coordinator.ToString();
            Endpoint = endpoint;
            Cluster = clusterId;
            var ep = node.GetEndpoint(endpoint);
            commandBinding = fromOutput || clusterId == ZclScenesCluster.CLUSTER_ID || ep?.GetInputCluster(clusterId) == null;
            if (commandBinding && !IsRemoteCommandCluster(ep, clusterId))
                throw new ArgumentException("The endpoint does not advertise a supported command output cluster.");
            cluster = (commandBinding ? ep?.GetOutputCluster(clusterId) : ep?.GetInputCluster(clusterId))
                ?? throw new ArgumentException("The endpoint does not advertise the requested cluster.");
            if (commandBinding) Reporting = "NotApplicable";
        }

        // Standard client clusters whose commands MIG translates into Receiver.Action.
        internal static readonly ushort[] RemoteCommandClusters = {
            ZclOnOffCluster.CLUSTER_ID, ZclLevelControlCluster.CLUSTER_ID, ZclScenesCluster.CLUSTER_ID
        };

        internal static bool IsRemoteCommandCluster(ZigBeeEndpoint ep, ushort clusterId) =>
            ep != null && ep.EndpointId > 0 && ep.EndpointId <= 240 &&
            (ep.ProfileId == 0x0104 || ep.ProfileId == 0xC05E) && RemoteCommandClusters.Contains(clusterId) &&
            ep.GetOutputCluster(clusterId) != null;

        internal static bool TryParseCluster(string value, out ushort id)
        {
            return TryParseId(value, out id) && (RemoteCommandClusters.Contains(id) ||
                id == ZclElectricalMeasurementCluster.CLUSTER_ID || id == ZclPowerConfigurationCluster.CLUSTER_ID);
        }

        internal static bool TryParseId(string value, out ushort id)
        {
            bool hex = value?.StartsWith("0x", StringComparison.OrdinalIgnoreCase) == true;
            return ushort.TryParse(hex ? value.Substring(2) : value,
                       hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture, out id);
        }

        internal static UnbindRequest ParseRemoval(MigInterfaceCommand request)
        {
            var source = request.GetOption(0);
            var mode = request.GetOption(3);
            var destination = request.GetOption(4);
            if (!ValidIeee(source) || !TryEndpoint(request.GetOption(1), out var ep) ||
                !TryParseId(request.GetOption(2), out var cluster)) return null;
            var unbind = new UnbindRequest { SrcAddress = new IeeeAddress(source), SrcEndpoint = ep, BindCluster = cluster };
            if (mode == "3" && ValidIeee(destination) && TryEndpoint(request.GetOption(5), out var destEp) &&
                request.OptionsString.Split('/').Length == 7)
            {
                unbind.DstAddrMode = 3;
                unbind.DstAddress = new IeeeAddress(destination);
                unbind.DstEndpoint = destEp;
            }
            else if (mode == "1" && TryParseId(destination, out var group) && request.OptionsString.Split('/').Length == 6)
            {
                unbind.DstAddrMode = 1;
                unbind.DstAddress = new IeeeAddress((ulong)group);
            }
            else return null;
            return unbind;
        }

        internal static bool ValidIeee(string text) => text.Length == 16 && ulong.TryParse(text,
            NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _);
        private static bool TryEndpoint(string text, out byte ep) =>
            byte.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out ep) && ep > 0 && ep < 255;

        internal static bool MatchesRemoval(BindingTable entry, UnbindRequest request) =>
            entry.SrcAddr.Equals(request.SrcAddress) && entry.SrcEndpoint == request.SrcEndpoint &&
            entry.ClusterId == request.BindCluster && entry.DstAddrMode == request.DstAddrMode &&
            (entry.DstAddrMode == 1 ? entry.DstGroupAddr == request.DstAddress.Value :
                entry.DstAddr.Equals(request.DstAddress) && entry.DstNodeEndpoint == request.DstEndpoint);

        internal async Task Inspect(bool ensure, bool readReporting = true)
        {
            Bound = await ReadBound().ConfigureAwait(false);
            if (!ensure || Bound)
            {
                Outcome = Bound ? (ensure ? "AlreadyPresent" : "Present") : "Absent";
            }
            else
            {
                var result = await Add().ConfigureAwait(false);
                if (!(result.Response is BindResponse response) || response.Status != ZdoStatus.SUCCESS)
                    throw new InvalidOperationException($"Bind failed: {result.Response?.ToString() ?? "no response"}");
                Bound = await ReadBound().ConfigureAwait(false);
                if (!Bound) throw new InvalidOperationException("Bind acknowledged but missing from the device binding table.");
                Outcome = "Added";
            }

            if (readReporting && !commandBinding) await InspectReporting().ConfigureAwait(false);
        }

        private async Task InspectReporting()
        {
            try
            {
                var result = await ReadReporting().ConfigureAwait(false);
                var record = (result.Response as ReadReportingConfigurationResponse)?.Records?
                    .FirstOrDefault(r => r.Direction == 0 && r.AttributeIdentifier == Attribute);
                switch (record?.Status)
                {
                    case ZclStatus.SUCCESS:
                        MinimumInterval = record.MinimumReportingInterval;
                        MaximumInterval = record.MaximumReportingInterval;
                        ReportableChange = record.ReportableChange;
                        Reporting = record.MaximumReportingInterval == ushort.MaxValue ? "Disabled" : "Configured";
                        break;
                    case ZclStatus.NOT_FOUND:
                        Reporting = "NotConfigured";
                        break;
                    case ZclStatus.UNSUPPORTED_ATTRIBUTE:
                    case ZclStatus.UNREPORTABLE_ATTRIBUTE:
                        if (Reporting != "Acknowledged") Reporting = "Unsupported";
                        break;
                }
            }
            catch (Exception e)
            {
                MigService.Log.Debug($"Could not read ZigBee reporting configuration: {e.Message}");
            }
        }

        internal static readonly (ushort Min, ushort Max, short Change) DefaultPowerReporting = (5, 30, 1);
        internal static readonly (ushort Min, ushort Max, short Change) DefaultBatteryReporting = (60, 3600, 2);

        internal static bool SupportsReporting(ushort clusterId, ushort attribute) =>
            (clusterId == ZclElectricalMeasurementCluster.CLUSTER_ID && attribute == ZclElectricalMeasurementCluster.ATTR_ACTIVEPOWER) ||
            (clusterId == ZclPowerConfigurationCluster.CLUSTER_ID && attribute == ZclPowerConfigurationCluster.ATTR_BATTERYPERCENTAGEREMAINING);

        internal async Task ConfigureReporting(ushort min, ushort max, short change, bool ensureBinding = false)
        {
            bool battery = Cluster == ZclPowerConfigurationCluster.CLUSTER_ID;
            if (!SupportsReporting(Cluster, Attribute) || max == 0 || max == ushort.MaxValue ||
                min > max || change <= 0 || (battery && change > 200))
                throw new ArgumentException("Invalid measurement reporting settings.");
            if (battery && ensureBinding)
            {
                // Mains-powered devices may expose Power Configuration without a battery.
                var read = await cluster.ReadAttribute(Attribute).ConfigureAwait(false);
                var record = (read?.Response as ReadAttributesResponse)?.Records?.FirstOrDefault(r => r.AttributeIdentifier == Attribute);
                if (record?.Status == ZclStatus.UNSUPPORTED_ATTRIBUTE)
                {
                    Reporting = "Unsupported";
                    return;
                }
                if (record?.Status != ZclStatus.SUCCESS) throw new InvalidOperationException("Could not verify the battery percentage attribute.");
            }
            await Inspect(ensureBinding, false).ConfigureAwait(false);
            if (!Bound) throw new InvalidOperationException("Connect the endpoint to the coordinator first.");
            var result = await WriteReporting(min, max, change).ConfigureAwait(false);
            ZclStatus status;
            if (result?.Response is ConfigureReportingResponse response)
            {
                var records = response.Records;
                if (records == null) status = response.Status; // Single-byte ZCL success response.
                else
                {
                    var record = records.FirstOrDefault(r => !r.Direction && r.AttributeIdentifier == Attribute);
                    if (record == null) throw new InvalidOperationException("Unexpected reporting response.");
                    status = record.Status;
                }
            }
            else if (result?.Response is DefaultResponse reply && reply.CommandIdentifier == ConfigureReportingCommand.COMMAND_ID)
                status = reply.StatusCode;
            else throw new InvalidOperationException("No reporting configuration response.");

            if (status == ZclStatus.UNSUPPORTED_ATTRIBUTE || status == ZclStatus.UNREPORTABLE_ATTRIBUTE ||
                status == ZclStatus.UNSUP_GENERAL_COMMAND || status == ZclStatus.UNSUPPORTED_CLUSTER)
            {
                Reporting = "Unsupported";
                return;
            }
            if (status != ZclStatus.SUCCESS) throw new InvalidOperationException($"Configure reporting failed: {status}");
            Reporting = "Acknowledged";
            await InspectReporting().ConfigureAwait(false);
        }

        private async Task<bool> ReadBound()
        {
            var entries = await ReadTable(ReadPage, Matches).ConfigureAwait(false);
            return entries.Any(Matches);
        }

        internal static async Task<List<BindingTable>> ReadTable(Func<byte, Task<CommandResult>> readPage,
            Func<BindingTable, bool> stopAt = null)
        {
            var table = new List<BindingTable>();
            int? total = null;
            while (true)
            {
                var index = table.Count;
                var result = await readPage((byte)index).ConfigureAwait(false);
                if (!(result?.Response is ManagementBindResponse page) || page.Status != ZdoStatus.SUCCESS)
                    throw new InvalidOperationException($"Binding table read failed: {result?.Response?.ToString() ?? "no response"}");
                var entries = page.BindingTableList;
                if (entries == null || page.StartIndex != index || index + entries.Count > page.BindingTableEntries ||
                    (total.HasValue && total.Value != page.BindingTableEntries))
                    throw new InvalidOperationException("Invalid binding table page.");
                total = page.BindingTableEntries;
                table.AddRange(entries);
                if (table.Count == total || (stopAt != null && entries.Any(stopAt))) return table;
                if (entries.Count == 0) throw new InvalidOperationException("Incomplete binding table.");
            }
        }

        private bool Matches(BindingTable b) =>
            node.IeeeAddress.Equals(b.SrcAddr) && b.SrcEndpoint == Endpoint && b.ClusterId == Cluster &&
            b.DstAddrMode == 3 && coordinator.Equals(b.DstAddr) && b.DstNodeEndpoint == CoordinatorEndpoint;

        internal virtual Task<CommandResult> ReadPage(byte index) => ReadPage(node, index);

        internal static Task<CommandResult> ReadPage(ZigBeeNode node, byte index)
        {
            var request = new ManagementBindRequest { DestinationAddress = new ZigBeeEndpointAddress(node.NetworkAddress), StartIndex = index };
            return node.SendTransaction(request, request);
        }

        internal virtual Task<CommandResult> Add() => cluster.Bind(coordinator, CoordinatorEndpoint);
        internal virtual Task<CommandResult> ReadReporting() => cluster.GetReporting(Attribute);
        internal virtual Task<CommandResult> WriteReporting(ushort min, ushort max, short change) =>
            cluster.SetReporting(Attribute, min, max, Cluster == ZclPowerConfigurationCluster.CLUSTER_ID ? (object)(byte)change : change);

        internal static bool IsLoadEndpoint(ushort profile, ushort device)
        {
            // HA outputs, outlets, smart plugs, lamps and ballasts; ZLL lamps and plug-in units.
            switch (profile)
            {
                case 0x0104:
                    return device == 0x0002 || device == 0x0003 || device == 0x0009 || device == 0x0051 ||
                        (device >= 0x0100 && device <= 0x0102) || (device >= 0x0108 && device <= 0x010D);
                case 0xC05E:
                    return device == 0x0000 || device == 0x0010 || device == 0x0100 || device == 0x0110 ||
                        device == 0x0200 || device == 0x0210 || device == 0x0220;
                default:
                    return false;
            }
        }
    }
}
