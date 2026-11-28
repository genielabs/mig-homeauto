using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using MIG.Interfaces.HomeAutomation;
using NUnit.Framework;
using ZigBeeNet;
using ZigBeeNet.Serialization;
using ZigBeeNet.Transport;
using ZigbeeNet.Hardware.ConBee;
using ZigBeeNet.ZCL;
using ZigBeeNet.ZCL.Clusters.General;
using ZigBeeNet.ZCL.Field;
using ZigBeeNet.ZDO;
using ZigBeeNet.ZDO.Command;
using ZigBeeNet.ZDO.Field;

namespace MIG.HomeAutomation.Tests;

public class ZigBeeBindingTests
{
    private static readonly IeeeAddress Lamp = new("CCCCCCFFFED460E1");
    private static readonly IeeeAddress Coordinator = new("00212EFFFF0597A0");
    private static ZigBeeNode NewNode(IeeeAddress address)
    {
        var node = new ZigBeeNode(new ConBeeNetworkManager(new ZigbeeDongleConBee(null)), address, 0xDAF2);
        var ep = new ZigBeeEndpoint(node, 1);
        ep.SetInputClusterIds(new List<ushort> { 6, 8, 0x0B04 });
        node.AddEndpoint(ep);
        return node;
    }

    // Binding records from the Studio Ambient management table, in ZigBee wire order.
    private static BindingTable Entry(string hex)
    {
        var entry = new BindingTable();
        entry.Deserialize(new DefaultDeserializer(Convert.FromHexString(hex)));
        return entry;
    }

    private sealed class Device : ZigBeeBinding
    {
        internal readonly List<BindingTable> Entries = new()
        {
            Entry("E160D4FEFFCCCCCC010020014F75"),
            Entry("E160D4FEFFCCCCCC01002001AC3B")
        };
        internal int Writes;
        internal bool Timeout, IgnoreBind, RefuseBind, ReportingUnavailable;
        internal Device(ushort cluster = 6) : base(NewNode(Lamp), 1, cluster, CoordinatorAddress) { }
        internal (ushort Min, ushort Max, short Change)? Settings;
        internal ZclStatus ConfigureStatus = ZclStatus.SUCCESS;
        internal override Task<CommandResult> WriteReporting(ushort min, ushort max, short change)
        {
            Settings = (min, max, change);
            return Task.FromResult(new CommandResult(new ConfigureReportingResponse { Status = ConfigureStatus }));
        }
        private static IeeeAddress CoordinatorAddress => ZigBeeBindingTests.Coordinator;

        internal override Task<CommandResult> ReadPage(byte index)
        {
            if (Timeout) return Task.FromResult(new CommandResult());
            return Task.FromResult(new CommandResult(new ManagementBindResponse {
                Status = ZdoStatus.SUCCESS, StartIndex = index, BindingTableEntries = (byte)Entries.Count,
                BindingTableList = Entries.GetRange(index, Math.Min(1, Entries.Count - index))
            }));
        }
        internal override Task<CommandResult> Add()
        {
            Writes++;
            if (!IgnoreBind && !RefuseBind) Entries.Add(Entry("E160D4FEFFCCCCCC01060003A09705FFFF2E210001"));
            return Task.FromResult(new CommandResult(new BindResponse { Status = RefuseBind ? ZdoStatus.NOT_SUPPORTED : ZdoStatus.SUCCESS }));
        }
        internal override Task<CommandResult> ReadReporting() => Task.FromResult(ReportingUnavailable ? new CommandResult() :
            new CommandResult(new ReadReportingConfigurationResponse { Records = new List<AttributeReportingStatusRecord> {
                new() { AttributeIdentifier = Attribute, Direction = 0, Status = ZclStatus.SUCCESS, MinimumReportingInterval = 1, MaximumReportingInterval = 65534 }
            }}));
    }

    [Test]
    public async Task PowerReportingDistinguishesAcknowledgementReadbackAndRefusal()
    {
        Assert.That(ZigBeeBinding.TryParseCluster("0x0B04", out var cluster), Is.True);
        var device = new Device(cluster);
        Assert.That(device.Attribute, Is.EqualTo(0x050B));
        Assert.ThrowsAsync<InvalidOperationException>(() => device.ConfigureReporting(5, 300, 1));
        Assert.That(device.Settings, Is.Null);
        device.Entries.Add(Entry("E160D4FEFFCCCCCC01040B03A09705FFFF2E210001"));
        await device.Inspect(true);
        Assert.That(device.Settings, Is.Null);
        Assert.ThrowsAsync<ArgumentException>(() => device.ConfigureReporting(61, 60, 1));
        Assert.ThrowsAsync<ArgumentException>(() => device.ConfigureReporting(0, 65535, 1));
        Assert.ThrowsAsync<ArgumentException>(() => device.ConfigureReporting(5, 300, 0));
        Assert.That(device.Settings, Is.Null);
        await device.ConfigureReporting(5, 300, 1);
        Assert.That(device.Settings, Is.EqualTo(((ushort)5, (ushort)300, (short)1)));
        Assert.That(device.MaximumInterval, Is.EqualTo(65534)); // Device readback, not echoed settings.
        Assert.That(device.Reporting, Is.EqualTo("Configured"));
        device.ReportingUnavailable = true;
        await device.ConfigureReporting(5, 300, 1);
        Assert.That(device.Reporting, Is.EqualTo("Acknowledged"));
        device.ConfigureStatus = ZclStatus.UNREPORTABLE_ATTRIBUTE;
        await device.ConfigureReporting(5, 300, 1);
        Assert.That(device.Reporting, Is.EqualTo("Unsupported"));
        Assert.That(device.Writes, Is.Zero);
    }

    [Test]
    public async Task ReadAndEnsurePreserveGroupsAndVerifyExactUnicastEntryAcrossPages()
    {
        var device = new Device();
        device.Entries.Add(Entry("E160D4FEFFCCCCCC01060003A09705FFFF2E210002"));
        var original = device.Entries.ToArray();
        await device.Inspect(false);
        Assert.That(device.Outcome, Is.EqualTo("Absent"));
        Assert.That(device.Writes, Is.Zero);
        Assert.That(device.Reporting, Is.EqualTo("Configured"));
        Assert.That(device.MaximumInterval, Is.EqualTo(65534));
        await device.Inspect(true);
        Assert.That(device.Outcome, Is.EqualTo("Added"));
        Assert.That(device.Bound, Is.True);
        await device.Inspect(true);
        Assert.That(device.Outcome, Is.EqualTo("AlreadyPresent"));
        Assert.That(device.Writes, Is.EqualTo(1));
        Assert.That(device.Entries.Count, Is.EqualTo(original.Length + 1));
        for (int i = 0; i < original.Length; i++) Assert.That(device.Entries[i], Is.SameAs(original[i]));
    }

    [TestCase(true, false, false, 0)]
    [TestCase(false, true, false, 1)]
    [TestCase(false, false, true, 1)]
    public void ReadTimeoutRefusalAndMissingReadbackDoNotProduceSuccess(bool timeout, bool ignore, bool refuse, int writes)
    {
        var device = new Device { Timeout = timeout, IgnoreBind = ignore, RefuseBind = refuse };
        Assert.ThrowsAsync<InvalidOperationException>(() => device.Inspect(true));
        Assert.That(device.Writes, Is.EqualTo(writes));
    }

    [Test]
    public async Task UnverifiedReportingIsIndependentOfVerifiedBinding()
    {
        var device = new Device { ReportingUnavailable = true };
        await device.Inspect(true);
        Assert.That(device.Bound, Is.True);
        Assert.That(device.Reporting, Is.EqualTo("Unknown"));
    }

    [TestCase(0x0104, 0x0051, true)] // metering smart plug
    [TestCase(0x0104, 0x0101, true)] // dimmable lamp
    [TestCase(0xC05E, 0x0000, true)] // ZLL lamp
    [TestCase(0x0104, 0x0000, false)] // HA controller with the same device ID
    [TestCase(0x0104, 0x0106, false)] // illuminance sensor
    [TestCase(0xC05E, 0x0820, false)] // remote
    public void OnlyLoadDescriptorsAreEligibleForAutomaticBinding(int profile, int device, bool eligible)
        => Assert.That(ZigBeeBinding.IsLoadEndpoint((ushort)profile, (ushort)device), Is.EqualTo(eligible));

    [Test]
    public void InclusionIgnoresKnownNodesAndWaitsForNewNodeDescriptors()
    {
        var inclusion = new ZigBee.Inclusion(new[] { Lamp.ToString() });
        var old = NewNode(Lamp);
        old.NodeDescriptor = new NodeDescriptor(0, 64, 0, false, 0, (byte)NodeDescriptor.LogicalType.ROUTER, 0, 64, false, 0);
        inclusion.Observe(old);
        var added = NewNode(new IeeeAddress("0123456789ABCDEF"));
        inclusion.Observe(added);
        Assert.That(inclusion.Completed.Task.IsCompleted, Is.False);
        added.NodeDescriptor = old.NodeDescriptor;
        inclusion.Observe(added);
        Assert.That(inclusion.Completed.Task.IsCompleted, Is.True);
        Assert.That(inclusion.Completed.Task.Result, Is.SameAs(added));
    }

    private sealed class TestTransport : ZigbeeDongleConBee, IZigBeeTransportTransmit
    {
        internal readonly BlockingCollection<ZigBeeApsFrame> Sent = new();
        internal TestTransport() : base(null) { }
        void IZigBeeTransportTransmit.SendCommand(ZigBeeApsFrame frame) => Sent.Add(frame);
    }

    private sealed class InclusionDriver : ZigBee
    {
        internal readonly BlockingCollection<string> Events = new();
        internal readonly BlockingCollection<(string Path, string Json)> BindingChecks = new();
        internal object? LastValue;
        internal InclusionDriver(ZigBeeNetworkManager manager) : base(manager) { }
        protected override void OnInterfacePropertyChanged(string domain, string source, string description, string path, object value)
        {
            if (path.EndsWith(".LastVerified") || path.EndsWith(".LastFailure"))
            {
                BindingChecks.Add((path, (string)value));
                return;
            }
            LastValue = value;
            Events.Add(path);
        }
        internal JsonElement ReadCheck(string path)
        {
            Assert.That(BindingChecks.TryTake(out var item, TimeSpan.FromSeconds(5)), Is.True);
            Assert.That(item.Path, Is.EqualTo(path));
            return JsonSerializer.Deserialize<JsonElement>(item.Json);
        }
    }

    [TestCase(false, "0700", "Configured")]
    [TestCase(false, "078C000B05", "Unsupported")]
    [TestCase(true, "0700", "Configured")]
    [TestCase(true, "078C000B05", "Unsupported")]
    public async Task PowerReportingUsesStandardFramesAndVerifiesTheDeviceResponse(bool inclusion, string response, string expected)
    {
        var radio = new TestTransport();
        var manager = new ConBeeNetworkManager(radio);
        var driver = new InclusionDriver(manager);
        manager.UpdateNode(new ZigBeeNode(manager, Coordinator, 0));
        var node = new ZigBeeNode(manager, Lamp, 0xDAF2);
        node.NodeDescriptor = new NodeDescriptor(0, 64, 0, false, 0, 1, 0, 64, false, 0);
        var ep = new ZigBeeEndpoint(node, 1) { ProfileId = 0x0104, DeviceId = 0x0053 };
        ep.SetInputClusterIds(new List<ushort> { 0x0B04 });
        node.AddEndpoint(ep);
        manager.NetworkState = ZigBeeNetworkState.ONLINE;
        if (!inclusion) manager.UpdateNode(node);
        var command = inclusion ? "HomeAutomation.ZigBee/0/Controller.NodeAdd" :
            $"HomeAutomation.ZigBee/{Lamp}/Reporting.Configure/1/0x0B04/0x050B/5/300/1";
        var task = Task.Run(() => (ResponseStatus)driver.InterfaceControl(new MigInterfaceCommand(command)));
        ZigBeeApsFrame Next(ushort cluster)
        {
            Assert.That(radio.Sent.TryTake(out var frame, TimeSpan.FromSeconds(5)), Is.True);
            Assert.That(frame!.Cluster, Is.EqualTo(cluster));
            return frame;
        }
        void Respond(ushort cluster, byte endpoint, byte[] data) => manager.ReceiveCommand(new ZigBeeApsFrame {
            SourceAddress = node.NetworkAddress, SourceEndpoint = endpoint, DestinationEndpoint = endpoint,
            Profile = endpoint == 0 ? (ushort)0 : (ushort)0x0104, Cluster = cluster, Payload = data
        });
        if (inclusion)
        {
            Next(0x0036); // Permit join
            manager.UpdateNode(node);
            driver.UpdateNode(node);
            Assert.That((await task.WaitAsync(TimeSpan.FromSeconds(5))).Message, Is.EqualTo(Lamp.ToString()));
            Next(0x0036); // Close joining before configuring the new node
            var empty = Next(0x0033);
            Respond(0x8033, 0, Convert.FromHexString($"{empty.Payload[0]:X2}00000000"));
            var bind = Next(0x0021);
            Assert.That(Convert.ToHexString(bind.Payload[1..]), Is.EqualTo("E160D4FEFFCCCCCC01040B03A09705FFFF2E210001"));
            Respond(0x8021, 0, new byte[] {bind.Payload[0], 0});
        }
        var table = Next(0x0033);
        Respond(0x8033, 0, Convert.FromHexString($"{table.Payload[0]:X2}00010001E160D4FEFFCCCCCC01040B03A09705FFFF2E210001"));
        var configure = Next(0x0B04);
        string interval = inclusion ? "1E00" : "2C01"; // Default 30 s versus caller-specified 300 s.
        Assert.That(Convert.ToHexString(configure.Payload[2..]), Is.EqualTo($"06000B05290500{interval}0100"));
        Respond(0x0B04, 1, Convert.FromHexString($"18{configure.Payload[1]:X2}{response}"));
        if (expected == "Configured")
        {
            var read = Next(0x0B04);
            Assert.That(Convert.ToHexString(read.Payload[2..]), Is.EqualTo("08000B05"));
            Respond(0x0B04, 1, Convert.FromHexString($"18{read.Payload[1]:X2}0900000B05290500{interval}0100"));
        }
        if (inclusion)
        {
            Assert.That(driver.Events.TryTake(out var path, TimeSpan.FromSeconds(5)), Is.True);
            Assert.That(path, Is.EqualTo("ZigBeeNode.Reporting.1.0B04.050B.Configuration"));
            var saved = driver.ReadCheck("ZigBeeNode.Binding.1.0B04.LastVerified");
            Assert.That(saved.GetProperty("Reporting").GetString(), Is.EqualTo(expected));
            Assert.That(saved.GetProperty("Bound").GetBoolean(), Is.True);
            Assert.That(saved.GetProperty("VerifiedAt").GetDateTime().Kind, Is.EqualTo(DateTimeKind.Utc));
            driver.UpdateNode(node);
        }
        else
        {
            var result = (ZigBeeBinding)await task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(result.Reporting, Is.EqualTo(expected));
            if (expected == "Configured")
            {
                Assert.That(result.MinimumInterval, Is.EqualTo(5));
                Assert.That(result.MaximumInterval, Is.EqualTo(300));
                Assert.That(result.ReportableChange, Is.EqualTo(1));
            }
        }
        Assert.That(radio.Sent.Count, Is.Zero);
    }

    [TestCase("full")]
    [TestCase("empty")]
    [TestCase("refused")]
    [TestCase("incomplete")]
    [TestCase("changed")]
    public async Task BindingListReadsWholeDeviceTableWithoutWrites(string scenario)
    {
        var radio = new TestTransport();
        var manager = new ConBeeNetworkManager(radio);
        var driver = new InclusionDriver(manager);
        manager.UpdateNode(new ZigBeeNode(manager, Coordinator, 0));
        manager.UpdateNode(new ZigBeeNode(manager, Lamp, 0x4567));
        manager.NetworkState = ZigBeeNetworkState.ONLINE;
        var result = Task.Run(() => driver.InterfaceControl(new MigInterfaceCommand(
            $"HomeAutomation.ZigBee/{Lamp}/Binding.List")));
        void Page(byte index, string payload)
        {
            Assert.That(radio.Sent.TryTake(out var frame, TimeSpan.FromSeconds(5)), Is.True);
            Assert.That(frame!.Cluster, Is.EqualTo(0x0033));
            Assert.That(frame.DestinationAddress, Is.EqualTo(0x4567));
            Assert.That(frame.Payload[1], Is.EqualTo(index));
            manager.ReceiveCommand(new ZigBeeApsFrame {
                SourceAddress=0x4567, SourceEndpoint=0, DestinationEndpoint=0, Profile=0, Cluster=0x8033,
                Payload=Convert.FromHexString($"{frame.Payload[0]:X2}" + payload)
            });
        }
        if (scenario == "empty") Page(0, "00000000");
        else
        {
            Page(0, "00020001" + "E160D4FEFFCCCCCC0B00FC013412");
            switch (scenario)
            {
                case "full": Page(1, "00020101" + "E160D4FEFFCCCCCC0B060003A09705FFFF2E210001"); break;
                case "refused": Page(1, "84"); break;
                case "incomplete": Page(1, "00020100"); break;
                case "changed": Page(1, "00010100"); break;
            }
        }
        var reply = await result.WaitAsync(TimeSpan.FromSeconds(5));
        if (scenario == "empty" || scenario == "full")
        {
            var list = (ZigBeeBindingList)reply;
            Assert.That(list.Coordinator, Is.EqualTo(Coordinator.ToString()));
            Assert.That(list.Entries.Length, Is.EqualTo(scenario == "empty" ? 0 : 2));
            if (scenario == "full")
            {
                var group = list.Entries[0];
                Assert.That(group.Source, Is.EqualTo(Lamp.ToString()));
                Assert.That(group.SourceEndpoint, Is.EqualTo(11));
                Assert.That(group.Cluster, Is.EqualTo(0xFC00));
                Assert.That(group.DestinationGroup, Is.EqualTo(0x1234));
                Assert.That(group.DestinationEndpoint, Is.Null);
                var unicast = list.Entries[1];
                Assert.That(unicast.Destination, Is.EqualTo(list.Coordinator));
                Assert.That(unicast.DestinationEndpoint, Is.EqualTo(1));
                Assert.That(unicast.DestinationGroup, Is.Null);
            }
        }
        else
        {
            Assert.That(reply, Is.TypeOf<ResponseStatus>());
            Assert.That(((ResponseStatus)reply).Status.ToString(), Is.EqualTo("Error"));
        }
        Assert.That(radio.Sent.Count, Is.Zero);
        Assert.That(driver.Events.Count, Is.Zero);
        Assert.That(driver.BindingChecks.Count, Is.Zero);
    }

    [TestCase("group")]
    [TestCase("coordinator")]
    [TestCase("already-absent")]
    [TestCase("refused")]
    [TestCase("still-present")]
    [TestCase("invalid")]
    public async Task BindingRemoveTargetsOnlyTheConfirmedRecord(string scenario)
    {
        const string source = "E160D4FEFFCCCCCC0B0600";
        const string group = source + "013412";
        const string coord = source + "03A09705FFFF2E210001";
        const string other = source + "03A09705FFFF2E210002";
        var radio = new TestTransport();
        var manager = new ConBeeNetworkManager(radio);
        var driver = new InclusionDriver(manager);
        manager.UpdateNode(new ZigBeeNode(manager, Coordinator, 0));
        manager.UpdateNode(new ZigBeeNode(manager, Lamp, 0x4567));
        manager.NetworkState = ZigBeeNetworkState.ONLINE;
        var destination = scenario == "group" ? "1/0x1234" : $"3/{Coordinator}/1";
        if (scenario == "invalid") destination = $"3/{Coordinator}";
        var pending = Task.Run(() => driver.InterfaceControl(new MigInterfaceCommand(
            $"HomeAutomation.ZigBee/{Lamp}/Binding.Remove/{Lamp}/11/6/{destination}")));
        void Exchange(ushort cluster, string request, string response)
        {
            Assert.That(radio.Sent.TryTake(out var frame, TimeSpan.FromSeconds(5)), Is.True);
            Assert.That(frame!.Cluster, Is.EqualTo(cluster));
            Assert.That(frame.DestinationAddress, Is.EqualTo(0x4567));
            Assert.That(Convert.ToHexString(frame.Payload[1..]), Is.EqualTo(request));
            manager.ReceiveCommand(new ZigBeeApsFrame {
                SourceAddress=0x4567, SourceEndpoint=0, DestinationEndpoint=0, Profile=0, Cluster=(ushort)(cluster | 0x8000),
                Payload=Convert.FromHexString($"{frame.Payload[0]:X2}" + response)
            });
        }
        if (scenario != "invalid")
        {
            var full = "00030003" + group + coord + other;
            var remaining = "00020002" + (scenario == "group" ? coord : group) + other;
            Exchange(0x0033, "00", scenario == "already-absent" ? remaining : full);
            if (scenario != "already-absent")
            {
                Exchange(0x0022, scenario == "group" ? group : coord, scenario == "refused" ? "84" : "00");
                if (scenario != "refused") Exchange(0x0033, "00", scenario == "still-present" ? full : remaining);
            }
        }
        var result = (ResponseStatus)await pending.WaitAsync(TimeSpan.FromSeconds(5));
        if (scenario == "group" || scenario == "coordinator" || scenario == "already-absent")
        {
            var entries = ((ZigBeeBindingList)result).Entries;
            Assert.That(entries.Length, Is.EqualTo(2));
            Assert.That(entries[1].DestinationEndpoint, Is.EqualTo(2));
            if (scenario != "group")
                Assert.That(driver.ReadCheck("ZigBeeNode.Binding.11.0006.LastVerified").GetProperty("Bound").GetBoolean(), Is.False);
        }
        else Assert.That(result.Status.ToString(), Is.EqualTo("Error"));
        Assert.That(driver.BindingChecks.Count, Is.Zero);
        Assert.That(radio.Sent.Count, Is.Zero);
    }

    [TestCase(true, true)]
    [TestCase(true, false)]
    [TestCase(false, false)]
    public async Task InclusionChecksBatterySupportThenBindsAndConfiguresTheAdvertisedEndpoint(bool hasBattery, bool reportable)
    {
        var radio = new TestTransport();
        var manager = new ConBeeNetworkManager(radio);
        var driver = new InclusionDriver(manager);
        manager.UpdateNode(new ZigBeeNode(manager, Coordinator, 0));
        var node = new ZigBeeNode(manager, Lamp, 0x4567) {
            NodeDescriptor = new NodeDescriptor(0, 64, 0, false, 0, 2, 0, 64, false, 0)
        };
        var ep = new ZigBeeEndpoint(node, 2) { ProfileId = 0x0104, DeviceId = 0x000C };
        ep.SetInputClusterIds(new List<ushort> { 1 });
        node.AddEndpoint(ep);
        manager.NetworkState = ZigBeeNetworkState.ONLINE;
        var timeout = TimeSpan.FromSeconds(5);
        ZigBeeApsFrame Next(ushort cluster)
        {
            Assert.That(radio.Sent.TryTake(out var frame, timeout), Is.True);
            Assert.That(frame!.Cluster, Is.EqualTo(cluster));
            return frame;
        }
        void Reply(ZigBeeApsFrame frame, string payload)
        {
            bool zdo = frame.Profile == 0;
            manager.ReceiveCommand(new ZigBeeApsFrame {
                SourceAddress = node.NetworkAddress, SourceEndpoint = frame.DestinationEndpoint, DestinationEndpoint = frame.SourceEndpoint,
                Profile = frame.Profile, Cluster = zdo ? (ushort)(frame.Cluster | 0x8000) : frame.Cluster,
                Payload = Convert.FromHexString((zdo ? $"{frame.Payload[0]:X2}" : $"18{frame.Payload[1]:X2}") + payload)
            });
        }
        var adding = Task.Run(() => driver.InterfaceControl(new MigInterfaceCommand("HomeAutomation.ZigBee/0/Controller.NodeAdd")));
        Next(0x0036);
        manager.UpdateNode(node);
        driver.UpdateNode(node);
        await adding.WaitAsync(timeout);
        Next(0x0036);
        var probe = Next(1);
        Assert.That(probe.DestinationEndpoint, Is.EqualTo(2));
        Assert.That(Convert.ToHexString(probe.Payload[2..]), Is.EqualTo("002100"));
        Reply(probe, hasBattery ? "0121000020C8" : "01210086");
        if (hasBattery)
        {
            const string entry = "E160D4FEFFCCCCCC02010003A09705FFFF2E210001";
            Reply(Next(0x0033), "00000000");
            var bind = Next(0x0021);
            Assert.That(Convert.ToHexString(bind.Payload[1..]), Is.EqualTo(entry));
            Reply(bind, "00");
            Reply(Next(0x0033), "00010001" + entry);
            var configure = Next(1);
            Assert.That(Convert.ToHexString(configure.Payload[2..]), Is.EqualTo("06002100203C00100E02"));
            Reply(configure, reportable ? "0700" : "078C002100");
            if (reportable)
            {
                var read = Next(1);
                Assert.That(Convert.ToHexString(read.Payload[2..]), Is.EqualTo("08002100"));
                Reply(read, "0900002100203C00100E02");
            }
        }
        Assert.That(driver.Events.TryTake(out var path, timeout), Is.True);
        Assert.That(path, Is.EqualTo("ZigBeeNode.Reporting.2.0001.0021.Configuration"));
        Assert.That(driver.LastValue, Is.EqualTo(reportable ? "Configured" : "Unsupported"));
        if (hasBattery)
            Assert.That(driver.ReadCheck("ZigBeeNode.Binding.2.0001.LastVerified").GetProperty("Attribute").GetInt32(), Is.EqualTo(33));
        else
            Assert.That(driver.BindingChecks.Count, Is.Zero);
        Assert.That(radio.Sent.Count, Is.Zero);
    }

    [TestCase(0x0104)]
    [TestCase(0xC05E)]
    public async Task InclusionBindsAdvertisedRemoteCommandsWithoutReadingAttributeReporting(int profile)
    {
        var radio = new TestTransport();
        var manager = new ConBeeNetworkManager(radio);
        var driver = new InclusionDriver(manager);
        manager.UpdateNode(new ZigBeeNode(manager, Coordinator, 0));
        var node = new ZigBeeNode(manager, new IeeeAddress("0102030405060708"), 0x4321) {
            NodeDescriptor = new NodeDescriptor(0, 64, 0, false, 0, 2, 0, 64, false, 0)
        };
        var ep = new ZigBeeEndpoint(node, 3) { ProfileId = (ushort)profile, DeviceId = 0x0820 };
        ep.SetInputClusterIds(new List<ushort> { 0, 4 });
        ep.SetOutputClusterIds(new List<ushort> { 5, 6, 8, 0x0300 });
        node.AddEndpoint(ep);
        manager.NetworkState = ZigBeeNetworkState.ONLINE;
        var timeout = TimeSpan.FromSeconds(5);
        ZigBeeApsFrame Next(ushort cluster)
        {
            Assert.That(radio.Sent.TryTake(out var frame, timeout), Is.True);
            Assert.That(frame!.Cluster, Is.EqualTo(cluster));
            return frame;
        }
        void Reply(ZigBeeApsFrame request, string body) => manager.ReceiveCommand(new ZigBeeApsFrame {
            SourceAddress = node.NetworkAddress, SourceEndpoint = 0, DestinationEndpoint = 0, Profile = 0,
            Cluster = (ushort)(request.Cluster | 0x8000), Payload = Convert.FromHexString($"{request.Payload[0]:X2}{body}")
        });

        var inclusion = Task.Run(() => driver.InterfaceControl(new MigInterfaceCommand("HomeAutomation.ZigBee/0/Controller.NodeAdd")));
        Next(0x0036);
        manager.UpdateNode(node);
        driver.UpdateNode(node);
        await inclusion.WaitAsync(timeout);
        Next(0x0036);

        // Retain a direct group binding; On/Off is also already bound to the coordinator.
        string Entry(int cluster) => $"080706050403020103{cluster:X2}0003A09705FFFF2E210001";
        var entries = new List<string> { "0807060504030201030600013412", Entry(6) };
        void ReplyWithTable() => Reply(Next(0x0033), $"00{entries.Count:X2}00{entries.Count:X2}{string.Concat(entries)}");
        foreach (var cluster in new[] { 6, 8, 5 })
        {
            ReplyWithTable();
            if (cluster != 6)
            {
                var bind = Next(0x0021);
                Assert.That(bind.DestinationAddress, Is.EqualTo(node.NetworkAddress));
                Assert.That(Convert.ToHexString(bind.Payload[1..]), Is.EqualTo(Entry(cluster)));
                Reply(bind, "00");
                entries.Add(Entry(cluster));
                ReplyWithTable();
            }
            Assert.That(driver.Events.TryTake(out var path, timeout), Is.True);
            Assert.That(path, Is.EqualTo($"ZigBeeNode.Binding.3.{cluster:X4}"));
            Assert.That(driver.ReadCheck(path + ".LastVerified").GetProperty("Bound").GetBoolean(), Is.True);
        }
        Assert.That(radio.Sent.Count, Is.Zero);
    }

    [Test]
    public async Task NodeAddClosesJoiningAndAttemptsBothDimmerBindingsEvenWhenDeviceRefusesReads()
    {
        var radio = new TestTransport();
        var manager = new ConBeeNetworkManager(radio);
        var driver = new InclusionDriver(manager);
        manager.UpdateNode(new ZigBeeNode(manager, Coordinator, 0));
        var known = new ZigBeeNode(manager, new IeeeAddress("0123456789ABCDEF"), 0x1234);
        known.NodeDescriptor = new NodeDescriptor(0, 64, 0, false, 0, 1, 0, 64, false, 0);
        manager.UpdateNode(known);
        manager.NetworkState = ZigBeeNetworkState.ONLINE;
        var timeout = TimeSpan.FromSeconds(5);
        var adding = Task.Run(() => (ResponseStatus)driver.InterfaceControl(
            new MigInterfaceCommand("HomeAutomation.ZigBee/0/Controller.NodeAdd")));
        Assert.That(radio.Sent.TryTake(out var open, timeout), Is.True);
        Assert.That(open!.Cluster, Is.EqualTo(0x0036));
        driver.UpdateNode(known);
        Assert.That(adding.IsCompleted, Is.False);

        var lamp = new ZigBeeNode(manager, Lamp, 0xDAF2) { NodeDescriptor = known.NodeDescriptor };
        var ep = new ZigBeeEndpoint(lamp, 1) { ProfileId = 0x0104, DeviceId = 0x0101 };
        ep.SetInputClusterIds(new List<ushort> { 6, 8 });
        lamp.AddEndpoint(ep);
        manager.UpdateNode(lamp);
        driver.UpdateNode(lamp);
        Assert.That((await adding.WaitAsync(timeout)).Message, Is.EqualTo(Lamp.ToString()));
        Assert.That(radio.Sent.TryTake(out var close, timeout), Is.True);
        Assert.That(close!.Cluster, Is.EqualTo(0x0036));
        Assert.That(close.Payload[1], Is.Zero);

        var paths = new List<string>();
        for (int i = 0; i < 2; i++)
        {
            Assert.That(radio.Sent.TryTake(out var read, timeout), Is.True);
            Assert.That(read!.Cluster, Is.EqualTo(0x0033));
            Assert.That(read.DestinationAddress, Is.EqualTo(0xDAF2));
            manager.ReceiveCommand(new ZigBeeApsFrame {
                SourceAddress = 0xDAF2, SourceEndpoint = 0, DestinationEndpoint = 0, Profile = 0, Cluster = 0x8033,
                Payload = new byte[] { read.Payload[0], (byte)ZdoStatus.NOT_SUPPORTED }
            });
            Assert.That(driver.Events.TryTake(out var path, timeout), Is.True);
            paths.Add(path!);
            var failure = driver.ReadCheck(path + ".LastFailure");
            Assert.That(failure.GetProperty("Message").GetString(), Does.Contain("NOT_SUPPORTED"));
            Assert.That(failure.GetProperty("At").GetDateTime().Kind, Is.EqualTo(DateTimeKind.Utc));
        }
        Assert.That(paths, Is.EquivalentTo(new[] { "ZigBeeNode.Binding.1.0006", "ZigBeeNode.Binding.1.0008" }));
        driver.UpdateNode(lamp);
        Assert.That(radio.Sent.Count, Is.Zero);
    }
}
