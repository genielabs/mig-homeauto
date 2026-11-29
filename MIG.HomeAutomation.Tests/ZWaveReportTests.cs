using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using ZWaveLib;
using ZWaveLib.CommandClasses;
using Driver = MIG.Interfaces.HomeAutomation.ZWave;

namespace MIG.HomeAutomation.Tests;

public class ZWaveReportTests
{
    private sealed class TestController : ZWaveController
    {
        public void Receive(NodeEvent report) => OnNodeUpdated(new NodeUpdatedEventArgs(report.Node.Id, report));
    }

    private sealed class TestDriver : Driver
    {
        public readonly Dictionary<string, object> Properties = new Dictionary<string, object>();
        public TestDriver(TestController controller) : base(controller) { }

        protected override void OnInterfacePropertyChanged(string domain, string source, string description, string path, object value)
        {
            Assert.That(source, Is.EqualTo("12"));
            Properties[path] = value;
        }
    }

    [Test]
    public void CapabilitiesArePublishedSeparatelyFromReadingsAndFromOtherNotificationTypes()
    {
        using var controller = new TestController();
        var driver = new TestDriver(controller);
        var node = new ZWaveNode(controller, 12);
        controller.Receive(new Meter().GetEvent(node, new byte[] { 0x32, 4, 0x81, 5 }));
        controller.Receive(new Meter().GetEvent(node, new byte[] { 0x32, 2, 1, 0x11, 42 }));
        var alarm = new Alarm();
        controller.Receive(alarm.GetEvent(node, new byte[] { 0x71, 8, 1, 0xa0 }));
        controller.Receive(alarm.GetEvent(node, new byte[] { 0x71, 2, 7, 2, 8, 1 }));
        controller.Receive(alarm.GetEvent(node, new byte[] { 0x71, 2, 5, 1, 4 }));
        var meter = JObject.Parse((string)driver.Properties["ZWaveNode.Meter.SupportedReport"]);
        Assert.That(meter["Scales"]!.Values<int>(), Is.EqualTo(new[] { 0, 2 }));
        Assert.That(driver.Properties["Meter.Watts"], Is.EqualTo(42));
        var types = JObject.Parse((string)driver.Properties["ZWaveNode.Notification.SupportedReport"]);
        Assert.That(types["Types"]!.Values<int>(), Is.EqualTo(new[] { 5, 7 }));
        Assert.That(driver.Properties["ZWaveNode.Notification.SupportedEvents.7"], Is.EqualTo("[3,8]"));
        Assert.That(driver.Properties["ZWaveNode.Notification.SupportedEvents.5"], Is.EqualTo("[2]"));
    }

    [TestCase("320221640030883c000000000000", "Meter.KilowattHour", 3180.604)]
    [TestCase("3202210907", "Meter.KilovoltAmpereHour", 7)]
    [TestCase("3202011107", "Meter.Watts", 7)]
    [TestCase("3202211907", "Meter.Pulses", 7)]
    [TestCase("3202a1240000099b000000000000", "Meter.AcVoltage", 245.9)]
    [TestCase("3202a16a04d2", "Meter.AcCurrent", 1.234)]
    [TestCase("3202a13226d6", "Meter.PowerFactor", 994.2)]
    [TestCase("3202a19226d6", "Meter.PowerFactor", 0.9942)]
    [TestCase("3202a13c0000020f00000000000000", "Meter.ReactivePower", 52.7)]
    [TestCase("3202c13aff850005005a01", "Meter.Export.ReactiveEnergy", -12.3)]
    [TestCase("3202410107", "Meter.Export.KilowattHour", 7)]
    [TestCase("3202231107", "ZWaveNode.Meter.Type.3.Scale.2.Rate.1", 7)]
    [TestCase("3202611107", "ZWaveNode.Meter.Type.1.Scale.2.Rate.3", 7)]
    public void MeterPublishesOneReadingWithItsDeclaredScaleAndPrecision(string frame, string path, double value)
    {
        using var controller = new TestController();
        var driver = new TestDriver(controller);
        var node = new ZWaveNode(controller, 12);
        node.CommandClasses.Add(new NodeCommandClass(0x32, 4));
        controller.Receive(new Meter().GetEvent(node, System.Convert.FromHexString(frame)));
        Assert.That(driver.Properties.Keys, Is.EquivalentTo(new[] { path }));
        Assert.That(driver.Properties[path], Is.EqualTo(value));
    }

    [Test]
    public void MeterAndSensorReportsKeepDirectionQuantityAndEndpointSeparate()
    {
        using var controller = new TestController();
        var driver = new TestDriver(controller);
        var node = new ZWaveNode(controller, 12);
        var channel = new MultiInstance();
        controller.Receive(channel.GetEvent(node, System.Convert.FromHexString("600d0200320221112a")));
        controller.Receive(channel.GetEvent(node, System.Convert.FromHexString("600d02003202411109")));
        controller.Receive(channel.GetEvent(node, System.Convert.FromHexString("600d02003202a13226d6")));
        controller.Receive(new SensorMultilevel().GetEvent(node, System.Convert.FromHexString("3105040105")));
        Assert.That(driver.Properties["Meter.Watts.2"], Is.EqualTo(42));
        Assert.That(driver.Properties["Meter.Export.Watts.2"], Is.EqualTo(9));
        Assert.That(driver.Properties["Meter.PowerFactor.2"], Is.EqualTo(994.2));
        Assert.That(driver.Properties["Sensor.Power"], Is.EqualTo(5));
        Assert.That(driver.Properties.Count, Is.EqualTo(4));
    }

    [Test]
    public void AssociationReportsKeepGroupsAndEndpointDestinationsDistinct()
    {
        using var controller = new TestController();
        var driver = new TestDriver(controller);
        var node = new ZWaveNode(controller, 12);
        var agi = new AssociationGroupInformation();
        controller.Receive(agi.GetEvent(node, new byte[] { 0x59, 4, 0x82,
            1, 0, 0, 1, 0, 0, 0, 2, 0, 0x20, 1, 0, 0, 0 }));
        Assert.That(JObject.Parse((string)driver.Properties["ZWaveNode.AssociationGroup.Info.1"])["Profile"]!.Value<int>(), Is.EqualTo(1));
        Assert.That(JObject.Parse((string)driver.Properties["ZWaveNode.AssociationGroup.Info.2"])["Profile"]!.Value<int>(), Is.EqualTo(0x2001));

        var mca = new MultiChannelAssociation();
        controller.Receive(mca.GetEvent(node, new byte[] { 0x8e, 3, 2, 5, 0, 1, 0, 3, 2 }));
        var group = JObject.Parse((string)driver.Properties["ZWaveNode.MultiChannelAssociation.Group.2"]);
        Assert.That(group["Nodes"]!.Values<int>(), Is.EqualTo(new[] { 1 }));
        Assert.That(group["Endpoints"]![0]!["NodeId"]!.Value<int>(), Is.EqualTo(3));
        Assert.That(group["Endpoints"]![0]!["Endpoint"]!.Value<int>(), Is.EqualTo(2));
        Assert.That(driver.Properties.Count, Is.EqualTo(3));
    }

    [TestCase("12/AssociationGroup.GetName", "ERR_INVALID_GROUP")]
    [TestCase("12/AssociationGroup.GetInfo/0", "ERR_INVALID_GROUP")]
    [TestCase("12/MultiChannelAssociation.Get/256", "ERR_INVALID_GROUP")]
    [TestCase("12/AssociationGroup.GetCommandList/x", "ERR_INVALID_GROUP")]
    [TestCase("99/MultiChannelAssociation.Get/1", "ERR_NODE_NOT_FOUND")]
    [TestCase("invalid/ZWavePlusInfo.Get", "ERR_NODE_NOT_FOUND")]
    public void InvalidAssociationReadsReturnAnErrorImmediately(string route, string expected)
    {
        using var controller = new TestController();
        controller.Nodes.Add(new ZWaveNode(controller, 12));
        var driver = new TestDriver(controller);
        var result = (ResponseText)driver.InterfaceControl(new MigInterfaceCommand("HomeAutomation.ZWave/" + route));
        Assert.That(result.ResponseValue, Is.EqualTo(expected));
    }

    [Test]
    public void ClearingMotionLeavesTheTamperFieldActive()
    {
        using var controller = new TestController();
        var driver = new TestDriver(controller);
        var node = new ZWaveNode(controller, 12);
        var alarm = new Alarm();
        controller.Receive(alarm.GetEvent(node, new byte[] { 0x71, 5, 0, 0, 0, 0xff, 7, 8, 0 }));
        controller.Receive(alarm.GetEvent(node, new byte[] { 0x71, 5, 0, 0, 0, 0xff, 7, 3, 0 }));
        controller.Receive(alarm.GetEvent(node, new byte[] { 0x71, 5, 0, 0, 0, 0xff, 7, 0, 1, 8 }));
        Assert.That(driver.Properties["Sensor.MotionDetect"], Is.EqualTo((byte)0));
        Assert.That(driver.Properties["Sensor.Tamper"], Is.EqualTo((byte)0xff));
    }
}
