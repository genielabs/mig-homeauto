using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MIG.Interfaces.HomeAutomation;
using NUnit.Framework;
using ZigBeeNet;
using ZigbeeNet.Hardware.ConBee;
using ZigBeeNet.Serialization;
using ZigBeeNet.ZCL.Clusters.General;
using ZigBeeNet.ZCL.Field;

namespace MIG.HomeAutomation.Tests;

public class ZigBeeMeasurementTests
{
    private static List<AttributeReport> Report(string hex)
    {
        var bytes = new DefaultDeserializer(Convert.FromHexString(hex));
        var records = new List<AttributeReport>();
        while (!bytes.IsEndOfStream())
        {
            var record = new AttributeReport();
            record.Deserialize(bytes);
            records.Add(record);
        }
        return records;
    }

    private static CommandResult Reply(string hex)
    {
        var bytes = new DefaultDeserializer(Convert.FromHexString(hex));
        var response = new ReadAttributesResponse { Records = new List<ReadAttributeStatusRecord>() };
        while (!bytes.IsEndOfStream())
        {
            var record = new ReadAttributeStatusRecord();
            record.Deserialize(bytes);
            response.Records.Add(record);
        }
        return new CommandResult(response);
    }

    private readonly List<(string Path, double Value)> events = new();

    [SetUp]
    public void Reset() => events.Clear();

    private ZigBeeMeasurements Reader(ushort cluster, Func<List<ushort>, Task<CommandResult>> read) =>
        new(cluster, read, (path, value) => events.Add((path, value)));

    [Test]
    public async Task SleepySensorGetsBothBatteryAttributesInOneRequestAndVoltageCanStandAlone()
    {
        var battery = Reader(1, attributes =>
        {
            Assert.That(attributes, Is.EquivalentTo(new[] { 0x20, 0x21 }));
            return Task.FromResult(Reply("210086200000201B")); // percentage unsupported, 2.7 V
        });
        Assert.That(await battery.ReadAsync(), Is.True);
        await battery.ReportAsync(Report("2100200D")); // 6.5%
        await battery.ReportAsync(Report("210020FF210020C9200020FF"));
        Assert.That(events, Is.EqualTo(new[] { ("ZigBeeNode.BatteryVoltage", 2.7), ("Status.Battery", 6.5) }));
    }

    [Test]
    public async Task SleepingSensorTimeoutDoesNotOverwriteItsLastReport()
    {
        var battery = Reader(1, _ => Task.FromResult(new CommandResult()));
        await battery.ReportAsync(Report("21002000"));
        Assert.That(await battery.ReadAsync(), Is.False);
        Assert.That(events, Is.EqualTo(new[] { ("Status.Battery", 0d) }));
    }

    [Test]
    public async Task ColdPowerReportsShareOneScaleReadAndPublishLatestSample()
    {
        var response = new TaskCompletionSource<CommandResult>();
        int calls = 0;
        var meter = Reader(0x0B04, attributes =>
        {
            Assert.That(attributes, Is.EquivalentTo(new[] { 0x0604, 0x0605, 0x0402, 0x0403 }));
            calls++;
            return response.Task;
        });
        var first = meter.ReportAsync(Report("0B05297B00"));
        await meter.ReportAsync(Report("0B0529D204"));
        Assert.That(events, Is.Empty);
        response.SetResult(Reply("040600210200050600210A00"));
        await first;
        await meter.ReportAsync(Report("0B0529F6FF")); // -10 raw
        await meter.ReportAsync(Report("0B05290080")); // invalid
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(events, Is.EqualTo(new[] { ("Meter.Watts", 246.8), ("Meter.Watts", -2d) }));
    }

    [TestCase("040686050686020486030486", 100)] // All four factors explicitly unsupported.
    [TestCase("0406860506860204002303000000030400230A000000", 30)] // Generic 3/10.
    [TestCase("0406002102000506860204002303000000030400230A000000", 20)] // AC multiplier, generic divisor.
    [TestCase("040686050600210400020486030486", 25)] // Default multiplier, AC divisor.
    [TestCase("0406002102000506002104000204002303000000030400230A000000", 50)] // Both AC factors win.
    public async Task ManualActivePowerResolvesEachFactorIndependently(string format, double watts)
    {
        var meter = Reader(0x0B04, attributes =>
        {
            Assert.That(attributes, Is.EquivalentTo(new[] { 0x050B, 0x0604, 0x0605, 0x0402, 0x0403 }));
            return Task.FromResult(Reply("0B0500296400" + format));
        });
        Assert.That(await meter.ReadAsync(), Is.True);
        Assert.That(events, Is.EqualTo(new[] { ("Meter.Watts", watts) }));
    }

    [TestCase("040686050686020486")] // Generic divisor not answered.
    [TestCase("050686020486030486")] // AC multiplier not answered.
    [TestCase("040686050686020486030401")] // Generic divisor returned FAILURE.
    [TestCase("0406860506860204860304002300000000")] // Explicit zero divisor.
    public async Task IncompleteOrInvalidScaleDoesNotPublishWatts(string format)
    {
        var meter = Reader(0x0B04, _ => Task.FromResult(Reply(format + "0B0500296400")));
        Assert.That(await meter.ReadAsync(), Is.False);
        Assert.That(events, Is.Empty);
    }

    [Test]
    public async Task PowerReportWaitsForScaleAfterTimeoutAndCanUpgradeToAcFactors()
    {
        var responses = new Queue<CommandResult>(new[] {
            new CommandResult(), Reply("040686050686020486030400230A0000000B0500296400"), new CommandResult()
        });
        var meter = Reader(0x0B04, _ => Task.FromResult(responses.Dequeue()));
        await meter.ReportAsync(Report("0B05296400"));
        Assert.That(events, Is.Empty);
        Assert.That(await meter.ReadAsync(), Is.True);
        Assert.That(await meter.ReadAsync(), Is.False);
        await meter.ReportAsync(Report("0B05293200")); // Retain the generic /10 after timeout.
        await meter.ReportAsync(Report("040621010005062102000B05293200")); // AC 1/2 now available.
        Assert.That(events, Is.EqualTo(new[] { ("Meter.Watts", 10d), ("Meter.Watts", 5d), ("Meter.Watts", 25d) }));
    }

    [Test]
    public async Task ManualEnergyReadScalesFull48BitCounterAndSigned24BitDemand()
    {
        var meter = Reader(0x0702, attributes =>
        {
            Assert.That(attributes, Is.EquivalentTo(new[] { 0, 0x0300, 0x0301, 0x0302, 0x0400 }));
            return Task.FromResult(Reply("000000250100000001000004002ACEFFFF00030030000103002201000002030022E80300"));
        });
        Assert.That(await meter.ReadAsync(), Is.True);
        Assert.That(events, Is.EquivalentTo(new[] { ("Meter.Watts", -50d), ("Meter.KilowattHour", 4294967.297) }));
        await meter.ReportAsync(Report("000025FFFFFFFFFFFF00042A000080"));
        Assert.That(events.Count, Is.EqualTo(2));
    }

    [TestCase("0003003001010386020386", false)] // non-electric
    [TestCase("00030030000103002201000002030022000000", false)] // zero divisor
    [TestCase("010386020386", false)] // unknown unit
    [TestCase("0003003000010386020386", true)] // optional factors explicitly unsupported
    public async Task EnergyRequiresUsableFormatting(string format, bool valid)
    {
        var meter = Reader(0x0702, _ => Task.FromResult(Reply("00000025030000000000" + format)));
        Assert.That(await meter.ReadAsync(), Is.EqualTo(valid));
        Assert.That(events.Count, Is.EqualTo(valid ? 1 : 0));
        if (valid) Assert.That(events[0], Is.EqualTo(("Meter.KilowattHour", 3d)));
    }

    private sealed class Driver : ZigBee
    {
        internal readonly List<(string Path, double Value)> Readings = new();
        internal readonly List<string> ReportPaths = new();
        protected override void OnInterfacePropertyChanged(string domain, string source, string description, string path, object value)
        {
            if (value is double reading) Readings.Add((path, reading));
            else
            {
                Assert.That(DateTimeOffset.TryParse((string)value, out _), Is.True);
                ReportPaths.Add(path);
            }
        }
    }

    [Test]
    public void LiveReportsUseTheSourceEndpointScaleAndTheFirstEndpointKeepsTheStandardPath()
    {
        const string ieee = "A4C13846AB61C261";
        var node = new ZigBeeNode(new ConBeeNetworkManager(new ZigbeeDongleConBee(null)), new IeeeAddress(ieee), 0x1234);
        foreach (byte id in new byte[] { 2, 1 })
        {
            var endpoint = new ZigBeeEndpoint(node, id);
            endpoint.SetInputClusterIds(new List<ushort> { 0x0B04 });
            node.AddEndpoint(endpoint);
        }
        var driver = new Driver();
        void Send(byte ep, string hex) => driver.ReceiveReport(ieee, new ReportAttributesCommand {
            SourceAddress = new ZigBeeEndpointAddress(0x1234, ep), ClusterId = 0x0B04, Reports = Report(hex)
        }, node);
        Send(1, "0B0529640004062101000506210A00");
        Send(2, "040621010005062101000B05296400");
        Send(1, "0B05293200");
        driver.ReceiveReport(ieee, new ReadAttributesResponse { ClusterId = 0x0B04,
            SourceAddress = new ZigBeeEndpointAddress(0x1234, 1) }, node);
        Send(1, "0B05290080"); // Invalid ActivePower sentinel.
        Send(1, "0406210100"); // Scaling alone is not a power report.
        Send(3, "0B05293200"); // Unknown endpoint.
        Assert.That(driver.ReportPaths, Is.EqualTo(new[] {
            "ZigBeeNode.Reporting.1.0B04.050B.LastReport", "ZigBeeNode.Reporting.2.0B04.050B.LastReport",
            "ZigBeeNode.Reporting.1.0B04.050B.LastReport" }));
        Assert.That(driver.Readings, Is.EqualTo(new[] { ("Meter.Watts", 10d), ("Meter.Watts.2", 100d), ("Meter.Watts", 5d) }));
    }
}
