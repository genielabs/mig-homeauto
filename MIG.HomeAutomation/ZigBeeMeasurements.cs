using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MIG.Interfaces.HomeAutomation.Commons;
using ZigBeeNet;
using ZigBeeNet.ZCL;
using ZigBeeNet.ZCL.Clusters.General;
using ZigBeeNet.ZCL.Field;
using Battery = ZigBeeNet.ZCL.Clusters.ZclPowerConfigurationCluster;
using Electrical = ZigBeeNet.ZCL.Clusters.ZclElectricalMeasurementCluster;
using Meter = ZigBeeNet.ZCL.Clusters.ZclMeteringCluster;

namespace MIG.Interfaces.HomeAutomation
{
    // One instance per remote endpoint and cluster. A watt or kWh sample is only
    // published once the device's formatting attributes are known.
    internal sealed class ZigBeeMeasurements
    {
        private readonly ushort cluster;
        private readonly Func<List<ushort>, Task<CommandResult>> read;
        private readonly Action<string, double> publish;
        private readonly object stateLock = new object();
        private uint? multiplier, divisor;
        private uint? genericPowerMultiplier, genericPowerDivisor;
        private bool acMultiplierUnsupported, acDivisorUnsupported;
        private byte? unit;
        private double? pendingWatts;
        private long? pendingEnergy;
        private bool readingFormat;
        private DateTime retryAfter;

        internal ZigBeeMeasurements(ushort cluster, Func<List<ushort>, Task<CommandResult>> read, Action<string, double> publish)
        {
            this.cluster = cluster;
            this.read = read;
            this.publish = publish;
        }

        internal static bool Supports(ushort cluster) =>
            cluster == Battery.CLUSTER_ID || cluster == Electrical.CLUSTER_ID || cluster == Meter.CLUSTER_ID;

        private List<ushort> FormatAttributes() => cluster == Electrical.CLUSTER_ID
            ? new List<ushort> { Electrical.ATTR_ACPOWERMULTIPLIER, Electrical.ATTR_ACPOWERDIVISOR,
                Electrical.ATTR_POWERMULTIPLIER, Electrical.ATTR_POWERDIVISOR }
            : new List<ushort> { Meter.ATTR_UNITOFMEASURE, Meter.ATTR_MULTIPLIER, Meter.ATTR_DIVISOR };

        internal Task<bool> ReadAsync()
        {
            if (cluster == Battery.CLUSTER_ID)
                return ReadAsync(new List<ushort> { Battery.ATTR_BATTERYPERCENTAGEREMAINING, Battery.ATTR_BATTERYVOLTAGE });

            var attributes = FormatAttributes();
            if (cluster == Electrical.CLUSTER_ID)
                attributes.Add(Electrical.ATTR_ACTIVEPOWER);
            else
                attributes.AddRange(new[] { Meter.ATTR_CURRENTSUMMATIONDELIVERED, Meter.ATTR_INSTANTANEOUSDEMAND });
            return ReadAsync(attributes);
        }

        private async Task<bool> ReadAsync(List<ushort> attributes)
        {
            var result = await read(attributes).ConfigureAwait(false);
            if (!(result?.Response is ReadAttributesResponse response) || response.Records == null) return false;
            lock (stateLock)
            {
                bool published = false;
                foreach (var record in response.Records)
                {
                    if (record.Status == ZclStatus.SUCCESS)
                        published |= Apply(record.AttributeIdentifier, record.AttributeValue);
                    else if (record.Status == ZclStatus.UNSUPPORTED_ATTRIBUTE)
                        MarkUnsupported(record.AttributeIdentifier);
                }
                return FlushMeter() || published;
            }
        }

        // Only an explicit device response establishes that a factor is absent.
        // A missing record or a timeout leaves the previous scale intact.
        private void MarkUnsupported(ushort id)
        {
            if (cluster == Electrical.CLUSTER_ID)
            {
                switch (id)
                {
                    case Electrical.ATTR_ACPOWERMULTIPLIER: acMultiplierUnsupported = true; break;
                    case Electrical.ATTR_ACPOWERDIVISOR: acDivisorUnsupported = true; break;
                    case Electrical.ATTR_POWERMULTIPLIER: genericPowerMultiplier = 1; break;
                    case Electrical.ATTR_POWERDIVISOR: genericPowerDivisor = 1; break;
                }
            }
            else if (cluster == Meter.CLUSTER_ID)
            {
                if (id == Meter.ATTR_MULTIPLIER) multiplier = 1;
                if (id == Meter.ATTR_DIVISOR) divisor = 1;
            }
        }

        internal async Task ReportAsync(IEnumerable<AttributeReport> reports)
        {
            lock (stateLock)
            {
                foreach (var report in reports) Apply(report.AttributeIdentifier, report.AttributeValue);
                FlushMeter();
                if ((!pendingWatts.HasValue && !pendingEnergy.HasValue) || readingFormat || DateTime.UtcNow < retryAfter) return;
                readingFormat = true;
                retryAfter = DateTime.UtcNow.AddMinutes(1);
            }
            try
            {
                await ReadAsync(FormatAttributes()).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                MigService.Log.Debug($"Could not read ZigBee meter scale: {e.Message}");
            }
            finally
            {
                lock (stateLock) readingFormat = false;
            }
        }

        private bool Apply(ushort id, object value)
        {
            switch (cluster)
            {
                case Battery.CLUSTER_ID:
                    if (!(value is byte raw)) break;
                    if (id == Battery.ATTR_BATTERYPERCENTAGEREMAINING && raw <= 200)
                        publish(ModuleEvents.Status_Battery, raw / 2D);
                    else if (id == Battery.ATTR_BATTERYVOLTAGE && raw != byte.MaxValue)
                        publish("ZigBeeNode.BatteryVoltage", raw / 10D);
                    else break;
                    return true;
                case Electrical.CLUSTER_ID:
                    if (id == Electrical.ATTR_ACPOWERMULTIPLIER && value is ushort powerMultiplier)
                    {
                        multiplier = powerMultiplier;
                        acMultiplierUnsupported = false;
                    }
                    if (id == Electrical.ATTR_ACPOWERDIVISOR && value is ushort powerDivisor)
                    {
                        divisor = powerDivisor;
                        acDivisorUnsupported = false;
                    }
                    if (id == Electrical.ATTR_POWERMULTIPLIER && value is uint genericMultiplier) genericPowerMultiplier = genericMultiplier;
                    if (id == Electrical.ATTR_POWERDIVISOR && value is uint genericDivisor) genericPowerDivisor = genericDivisor;
                    if (id == Electrical.ATTR_ACTIVEPOWER && value is short watts)
                        pendingWatts = watts == short.MinValue ? (double?)null : watts;
                    break;
                case Meter.CLUSTER_ID:
                    if (id == Meter.ATTR_UNITOFMEASURE && value is byte measure) unit = measure;
                    if (id == Meter.ATTR_MULTIPLIER && value is uint meterMultiplier) multiplier = meterMultiplier;
                    if (id == Meter.ATTR_DIVISOR && value is uint meterDivisor) divisor = meterDivisor;
                    if (id == Meter.ATTR_CURRENTSUMMATIONDELIVERED && value is long total)
                        pendingEnergy = total >= 0 && total < 0xFFFFFFFFFFFFL ? total : (long?)null;
                    if (id == Meter.ATTR_INSTANTANEOUSDEMAND && value is int demand)
                    {
                        // ZigBeeNet 1.5 deserializes int24 without extending the sign bit.
                        int signed = (demand << 8) >> 8;
                        pendingWatts = signed == -0x800000 ? (double?)null : signed * 1000D;
                    }
                    break;
            }
            return false;
        }

        private bool FlushMeter()
        {
            if (cluster == Meter.CLUSTER_ID && unit.HasValue && unit != 0)
            {
                // Metering also covers gas, water and other non-electrical quantities.
                pendingWatts = null;
                pendingEnergy = null;
            }
            var sampleMultiplier = acMultiplierUnsupported ? genericPowerMultiplier : multiplier;
            var sampleDivisor = acDivisorUnsupported ? genericPowerDivisor : divisor;
            if (!sampleMultiplier.HasValue || sampleMultiplier == 0 || !sampleDivisor.HasValue || sampleDivisor == 0 ||
                (cluster == Meter.CLUSTER_ID && unit != 0)) return false;
            bool hasSample = pendingWatts.HasValue || pendingEnergy.HasValue;
            if (pendingWatts.HasValue) publish(ModuleEvents.Meter_Watts, pendingWatts.Value * sampleMultiplier.Value / sampleDivisor.Value);
            if (pendingEnergy.HasValue) publish(ModuleEvents.Meter_KwHour, (double)pendingEnergy.Value * sampleMultiplier.Value / sampleDivisor.Value);
            pendingWatts = null;
            pendingEnergy = null;
            return hasSample;
        }
    }
}
