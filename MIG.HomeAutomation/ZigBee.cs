/*
  This file is part of MIG (https://github.com/genielabs/mig-service-dotnet)
 
  Copyright (2012-2023) G-Labs (https://github.com/genielabs)

  Licensed under the Apache License, Version 2.0 (the "License");
  you may not use this file except in compliance with the License.
  You may obtain a copy of the License at

    http://www.apache.org/licenses/LICENSE-2.0

  Unless required by applicable law or agreed to in writing, software
  distributed under the License is distributed on an "AS IS" BASIS,
  WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
  See the License for the specific language governing permissions and
  limitations under the License.
*/

/*
 *     Author: Generoso Martello <gene@homegenie.it>
 *     Project Homepage: https://github.com/genielabs/mig-service-dotnet
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Serialization;
using MIG.Config;
using MIG.Interfaces.HomeAutomation.Commons;
using ZigBeeNet;
using ZigBeeNet.App.Basic;
using ZigBeeNet.App.Discovery;
using ZigBeeNet.App.IasClient;
using ZigBeeNet.DataStore.Json;
using ZigbeeNet.Hardware.ConBee;
using ZigBeeNet.Hardware.Digi.XBee;
using ZigBeeNet.Hardware.Ember;
using ZigBeeNet.Hardware.TI.CC2531;
using ZigBeeNet.Tranport.SerialPort;
using ZigBeeNet.Transaction;
using ZigBeeNet.Transport;
using ZigBeeNet.Util;
using ZigBeeNet.ZCL;
using ZigBeeNet.ZCL.Clusters;
using ZigBeeNet.ZCL.Clusters.ColorControl;
using ZigBeeNet.ZCL.Clusters.General;
using ZigBeeNet.ZCL.Clusters.IasZone;
using ZigBeeNet.ZCL.Clusters.Identify;
using ZigBeeNet.ZCL.Clusters.LevelControl;
using ZigBeeNet.ZCL.Clusters.OnOff;
using ZigBeeNet.ZCL.Clusters.Scenes;
using ZigBeeNet.ZDO.Command;
using ZigBeeNet.ZDO;
using ZigBeeNet.ZDO.Field;

namespace MIG.Interfaces.HomeAutomation
{

    public class ZigBee : MigInterface
    {

        #region MigInterface API commands and events
        
        public enum Commands
        {
            NotSet,

            Controller_Discovery,
            Controller_NodeAdd,
            Controller_NodeRemove,
            Controller_SoftReset,
            Controller_HardReset,
            Controller_HealNetwork,
            Controller_NodeNeighborUpdate,
            Controller_NodeRoutingInfo,
            
            ManufacturerName_Get,
            ModelIdentifier_Get,
            NodeInfo_Get,

            Basic_Get,
            Basic_Set,

            Control_On,
            Control_Off,
            Control_Toggle,
            Control_Level,
            Control_ColorHsb,

            Thermostat_ModeGet,
            Thermostat_ModeSet,
            Thermostat_SetPointGet,
            Thermostat_SetPointSet,
            Thermostat_FanModeGet,
            Thermostat_FanModeSet,
            Thermostat_FanStateGet,
            Thermostat_OperatingStateGet,

            DoorLock_Set,
            DoorLock_Get,
            Binding_Get,
            Binding_Ensure,
            Battery_Get,
            Meter_Get,
            Reporting_Configure,
            Control_ColorTemperature,
            Color_Get,
            Color_Reporting,
            Binding_List,
            Binding_Remove
        }

        // ZigBee specific events
        const string EventPath_WakeUpInterval
            = "ZigBeeNode.WakeUpInterval";
        const string EventPath_Battery
            = "ZigBeeNode.Battery";
        const string EventPath_NodeInfo
            = "ZigBeeNode.NodeInfo";
        const string EventPath_RoutingInfo
            = "ZigBeeNode.RoutingInfo";
        const string EventPath_ManufacturerName
            = "ZigBeeNode.ManufacturerName";
        const string EventPath_ModelIdentifier
            = "ZigBeeNode.ModelIdentifier";
        const string EventPath_VersionReport
            = "ZigBeeNode.VersionReport";
        const string EventPath_GenericDeviceType
            = "ZigBeeNode.GenericDeviceType";
        const string EventPath_Endpoints
            = "ZigBeeNode.Endpoints";

        #endregion
        
        #region Private fields

        private const int NumberOfAddAttempts = 120;
        private const int NumberOfRemoveAttempts = 60;
        private const int DelayBetweenAttempts = 500;

        private ZigBeeNetworkManager networkManager;
        private ZigBeeSerialPort zigbeePort;
        private IZigBeeTransportTransmit transportTransmit;

        private readonly object inclusionLock = new object();
        private Inclusion pendingInclusion;
        private readonly SemaphoreSlim bindingLock = new SemaphoreSlim(1);
        private readonly ConditionalWeakTable<ZclCluster, ZigBeeMeasurements> measurements =
            new ConditionalWeakTable<ZclCluster, ZigBeeMeasurements>();
        private readonly ConditionalWeakTable<ZclCluster, ZigBeeColor> colors = new ConditionalWeakTable<ZclCluster, ZigBeeColor>();
        private readonly ConditionalWeakTable<ZclCluster, ZigBeeThermostat> thermostats =
            new ConditionalWeakTable<ZclCluster, ZigBeeThermostat>();
        private string lastRemovedNode;
        private readonly ConditionalWeakTable<ZigBeeNode, ZigBeeIasZones> iasZones = new ConditionalWeakTable<ZigBeeNode, ZigBeeIasZones>();
        private const string ZigBeeModulesDb = "zigbee_modules.xml";

        #endregion
        
        #region MIG Interface members

        public event InterfaceModulesChangedEventHandler InterfaceModulesChanged;
        public event InterfacePropertyChangedEventHandler InterfacePropertyChanged;

        public bool IsEnabled { get; set; }

        public ZigBee() { }

        internal ZigBee(ZigBeeNetworkManager manager)
        {
            networkManager = manager;
        }

        public List<Option> Options { get; set; }

        public void OnSetOption(Option option)
        {
            if (IsEnabled)
                Connect();
        }

        List<InterfaceModule> modules = new List<InterfaceModule>();
        public List<InterfaceModule> GetModules()
        {
            return modules;
        }

        public bool IsConnected
        {
            get
            {
                return networkManager != null && networkManager.NetworkState == ZigBeeNetworkState.ONLINE;
            }
        }

        public object InterfaceControl(MigInterfaceCommand request)
        {
            var returnValue = new ResponseStatus(Status.Ok);
            bool raiseEvent = false;
            string eventParameter = ModuleEvents.Status_Level;
            string eventValue = "";

            // Check if controller is ready
            if (!IsConnected)
            {
                return new ResponseStatus(Status.Error, "Controller not connected.");
            }

            Commands command;
            Enum.TryParse(request.Command.Replace(".", "_"), out command);
            if (command == Commands.Binding_List || command == Commands.Binding_Remove)
            {
                if (!ZigBeeBinding.ValidIeee(request.Address))
                    return new ResponseStatus(Status.Error, "Expected device IEEE address.");
                UnbindRequest removal = null;
                if (command == Commands.Binding_Remove && (removal = ZigBeeBinding.ParseRemoval(request)) == null)
                    return new ResponseStatus(Status.Error, "Expected source IEEE, endpoint, cluster, destination mode and exact destination.");
                return DeviceBindingTable(networkManager, new IeeeAddress(request.Address), removal).GetAwaiter().GetResult();
            }
            if (command == Commands.Binding_Get || command == Commands.Binding_Ensure || command == Commands.Reporting_Configure)
            {
                if (request.Address.Length != 16 || !ulong.TryParse(request.Address, NumberStyles.AllowHexSpecifier,
                        CultureInfo.InvariantCulture, out _) ||
                    !byte.TryParse(request.GetOption(0), NumberStyles.None, CultureInfo.InvariantCulture, out var ep) ||
                    ep < 1 || ep > 240 || !ZigBeeBinding.TryParseCluster(request.GetOption(1), out var clusterId))
                    return new ResponseStatus(Status.Error, "Expected device IEEE address, endpoint (1-240) and cluster (0x0001, 0x0005, 0x0006, 0x0008 or 0x0B04).");
                (ushort Min, ushort Max, short Change)? reporting = null;
                if (command == Commands.Reporting_Configure)
                {
                    if (!ZigBeeBinding.TryParseId(request.GetOption(2), out var attribute) ||
                        !ZigBeeBinding.SupportsReporting(clusterId, attribute) ||
                        !ushort.TryParse(request.GetOption(3), NumberStyles.None, CultureInfo.InvariantCulture, out var min) ||
                        !ushort.TryParse(request.GetOption(4), NumberStyles.None, CultureInfo.InvariantCulture, out var max) ||
                        !short.TryParse(request.GetOption(5), NumberStyles.None, CultureInfo.InvariantCulture, out var change))
                        return new ResponseStatus(Status.Error, "Expected BatteryPercentageRemaining or ActivePower attribute, minimum and maximum seconds and raw change.");
                    reporting = (min, max, change);
                }
                var manager = networkManager;
                var target = manager?.GetNode(new IeeeAddress(request.Address));
                if (target == null || target.NetworkAddress == 0)
                    return new ResponseStatus(Status.Error, "Unknown ZigBee device.");
                return InspectBinding(manager, target, ep, clusterId, command == Commands.Binding_Ensure, reporting).GetAwaiter().GetResult();
            }
            var node = networkManager.GetNode(new IeeeAddress(request.Address));
            
            // controller commands

            if (request.Address == "0") // "0" = controller
            {

                switch (command)
                {
                    case Commands.Controller_NodeAdd:
                        return IncludeNode(networkManager);
                    case Commands.Controller_NodeRemove:
                        var nodeId = request.GetOption(0);
                        var nodeToRemove = networkManager.GetNode(new IeeeAddress(nodeId));
                        if (nodeToRemove != null && nodeToRemove.NetworkAddress > 0)
                        {
                            lastRemovedNode = "";
                            new Thread(()=>
                            {
                                networkManager
                                    .Leave(nodeToRemove.NetworkAddress, nodeToRemove.IeeeAddress, true)
                                    .Wait();
                                if (String.IsNullOrEmpty(lastRemovedNode)) RemoveNode(nodeToRemove);
                            }).Start();
                            for (int i = 0; i < NumberOfRemoveAttempts; i++)
                            {
                                if (!String.IsNullOrEmpty(lastRemovedNode))
                                {
                                    break;
                                }
                                Thread.Sleep(DelayBetweenAttempts);
                            }
                            returnValue = new ResponseStatus(Status.Ok, $"Removed node {lastRemovedNode}.");
                        }
                        else
                        {
                            returnValue = new ResponseStatus(Status.Error, $"Unknown node {nodeId}.");
                        }
                        break;
                    case Commands.Controller_SoftReset:
                        SoftReset();
                        break;
                    default:
                        returnValue = new ResponseStatus(Status.Error, "Command not understood.");
                        break;
                }
                return returnValue;
            }
            
            // node commands

            var module = modules.Find((m) => m.Address == request.Address);
            if (module == null)
            {
                return new ResponseStatus(Status.Error, $"Unknown node {request.Address}.");
            }
            var nodeData = module.CustomData as ZigBeeNodeData;

            if (node == null)
            {
                return new ResponseStatus(Status.Error, "Could not get node instance.");
            }
            if (command == Commands.Battery_Get || command == Commands.Meter_Get)
                return ReadMeasurements(node, command).GetAwaiter().GetResult();
            if (command == Commands.Basic_Get || command == Commands.Thermostat_ModeGet || command == Commands.Thermostat_ModeSet ||
                command == Commands.Thermostat_SetPointGet || command == Commands.Thermostat_SetPointSet ||
                command == Commands.Thermostat_OperatingStateGet)
            {
                var thermostat = PrimaryThermostatEndpoint(node);
                if (thermostat != null)
                    return ThermostatFor(node, thermostat).Control(command, request).GetAwaiter().GetResult();
                if (command != Commands.Basic_Get) return new ResponseStatus(Status.Error, "No thermostat cluster on device.");
            }
            if (command == Commands.Control_ColorTemperature || command == Commands.Color_Get || command == Commands.Color_Reporting)
            {
                bool set = command == Commands.Control_ColorTemperature;
                int kelvin = 0;
                if (set && (!int.TryParse(request.GetOption(0), NumberStyles.None, CultureInfo.InvariantCulture, out kelvin) || kelvin <= 0))
                    return new ResponseStatus(Status.Error, "Expected color temperature in kelvin.");
                string ep = request.GetOption(set ? 1 : 0);
                byte endpointId = 0;
                if (!string.IsNullOrEmpty(ep) && (!byte.TryParse(ep, out endpointId) || endpointId < 1 || endpointId > 240))
                    return new ResponseStatus(Status.Error, "Invalid endpoint.");
                try { return ColorCommand(node, command, kelvin, endpointId).GetAwaiter().GetResult(); }
                catch (Exception e) { return new ResponseStatus(Status.Error, e.Message); }
            }
            if (command == Commands.Basic_Get)
            {
                try
                {
                    return ReadClusterLevelData(node, nodeData).GetAwaiter().GetResult()
                        ? new ResponseStatus(Status.Ok)
                        : new ResponseStatus(Status.Error, "No on/off or level value available.");
                }
                catch (Exception e)
                {
                    return new ResponseStatus(Status.Error, e.Message);
                }
            }
            // Target the endpoint advertising the command, including on multi-endpoint lights.
            var endpoint = node.GetEndpoints().FirstOrDefault();
            int requiredCluster = -1;
            switch (command)
            {
                case Commands.Control_On:
                case Commands.Control_Off:
                case Commands.Control_Toggle: requiredCluster = ZclOnOffCluster.CLUSTER_ID; break;
                case Commands.Control_Level: requiredCluster = ZclLevelControlCluster.CLUSTER_ID; break;
                case Commands.Control_ColorHsb: requiredCluster = ZclColorControlCluster.CLUSTER_ID; break;
            }
            if (requiredCluster >= 0)
                endpoint = CommandEndpoint(node, requiredCluster);
            if (endpoint == null)
            {
                return new ResponseStatus(Status.Error, "Could not determine node endpoint address.");
            }
            ZigBeeEndpointAddress endpointAddress = endpoint.GetEndpointAddress();
            var cluster = LightStateCluster(node, endpoint);
            if (requiredCluster >= 0 && cluster != null)
            {
                try { return ControlColorLight(node, endpoint, cluster, nodeData, command, request).GetAwaiter().GetResult(); }
                catch (Exception e) { return new ResponseStatus(Status.Error, e.Message); }
            }

            switch (command)
            {
                case Commands.Control_On:
                    networkManager
                        .Send(endpointAddress, new OnCommand());
                    nodeData.SetOnOff(true);
                    eventValue = nodeData.Level.ToString(CultureInfo.InvariantCulture);
                    raiseEvent = true;
                    break;

                case Commands.Control_Off:
                    networkManager
                        .Send(endpointAddress, new OffCommand());
                    nodeData.SetOnOff(false);
                    eventValue = nodeData.Level.ToString(CultureInfo.InvariantCulture);
                    raiseEvent = true;
                    break;

                case Commands.Control_Toggle:
                    nodeData.SetOnOff(nodeData.Level <= 0);
                    networkManager
                        .Send(endpointAddress, new ToggleCommand());
                    eventValue = nodeData.Level.ToString(CultureInfo.InvariantCulture);
                    raiseEvent = true;
                    break;

                case Commands.Control_Level:
                    var level = int.Parse(request.GetOption(0));
                    nodeData.SetLevelWithOnOff(level / 100D);
                    SetLevel(endpointAddress, level / 100d, nodeData.Transition);
                    eventValue = nodeData.Level.ToString(CultureInfo.InvariantCulture);
                    raiseEvent = true;
                    break;

                case Commands.NodeInfo_Get:
                    _ = RefreshNodeInfo(node, nodeData);
                    break;
                default:
                    returnValue = new ResponseStatus(Status.Error, "Command not understood.");
                    break;
            }

            if (raiseEvent)
            {
                OnInterfacePropertyChanged(this.GetDomain(), node.IeeeAddress.ToString(), "ZigBee Node", eventParameter, eventValue);
            }
            return returnValue;
        }

        public bool Connect()
        {
            Disconnect();
            // load cached modules
            lock (modules) DeserializeModules(ZigBeeModulesDb, modules);
            // initialize controller
            string portName = this.GetOption("Port")?.Value;
            if (String.IsNullOrEmpty(portName))
            {
                return false;
            }

            string fc = this.GetOption("FlowControl")?.Value;
            var flowControl = fc == "1" ? FlowControl.FLOWCONTROL_OUT_XONOFF : fc == "2" ? FlowControl.FLOWCONTROL_OUT_RTSCTS : FlowControl.FLOWCONTROL_OUT_NONE;
            string br = this.GetOption("BaudRate")?.Value;
            if (!int.TryParse(br, out var baudRate))
            {
                baudRate = 115200;
            }

            zigbeePort = new ZigBeeSerialPort(portName, baudRate, flowControl);

            string driverName = this.GetOption("Driver").Value;
            if (String.IsNullOrEmpty(driverName))
            {
                return false;
            }
            
            switch (driverName)
            {
                case "cc2531":
                    transportTransmit = new ZigBeeDongleTiCc2531(zigbeePort); 
                    break;
                case "xbee":
                    transportTransmit = new ZigBeeDongleXBee(zigbeePort);
                    break;
                case "ember":
                    transportTransmit = new ZigBeeDongleEzsp(zigbeePort);
                    break;
                default: // "conbee"
                    transportTransmit = new ZigbeeDongleConBee(zigbeePort); 
                    break;
            }
            networkManager = transportTransmit is ZigbeeDongleConBee conBee
                ? new ConBeeNetworkManager(conBee, ReportZoneStatus)
                : new ZigBeeNetworkManager(new ZigBeeIasTransport(transportTransmit, ReportZoneStatus));

            var dataStore = new JsonNetworkDataStore(GetDbFullPath());
            networkManager.SetNetworkDataStore(dataStore);
            // Add discovery extension
            ZigBeeDiscoveryExtension discoveryExtension = new ZigBeeDiscoveryExtension();
            discoveryExtension.SetUpdatePeriod(60);
            networkManager.AddExtension(discoveryExtension);

            // Initialise the network
            networkManager.Initialize();

            // Add events listeners
            networkManager.AddCommandListener(new ZigBeeTransaction(networkManager));
            networkManager.AddCommandListener(new ZigBeeCommandListener(this));
            networkManager.AddNetworkNodeListener(new ZigBeeNetworkNodeListener(this));
            // Add other extensions
            networkManager.AddSupportedClientCluster(ZclOnOffCluster.CLUSTER_ID);
            networkManager.AddSupportedClientCluster(ZclLevelControlCluster.CLUSTER_ID);
            networkManager.AddSupportedClientCluster(ZclColorControlCluster.CLUSTER_ID);
            networkManager.AddSupportedClientCluster(ZclPowerConfigurationCluster.CLUSTER_ID);
            networkManager.AddSupportedClientCluster(ZclElectricalMeasurementCluster.CLUSTER_ID);
            networkManager.AddSupportedClientCluster(ZclMeteringCluster.CLUSTER_ID);
            networkManager.AddExtension(new ZigBeeBasicServerExtension());
            networkManager.AddExtension(new ZigBeeIasCieExtension());

            // Start network manager
            ZigBeeStatus startupSucceded = networkManager.Startup(false);
            
            if (startupSucceded == ZigBeeStatus.SUCCESS)
            {
                // disable node joining
                ZigBeeNode coord = networkManager.GetNode(0);
                coord.PermitJoin(false);
                OnInterfaceModulesChanged(this.GetDomain());
                return true;
            }

            return false;
        }

        public void Disconnect()
        {
            lock (inclusionLock) pendingInclusion?.Completed.TrySetResult(null);
            if (networkManager != null && networkManager.Transport != null)
            {
                zigbeePort.Close();
                transportTransmit.Shutdown();
                networkManager.Shutdown();
                zigbeePort = null;
                transportTransmit = null;
                networkManager = null;
            }
            lock (modules) modules.Clear();
        }

        public bool IsDevicePresent()
        {
            return true;
        }

        #endregion
        
        public void RouteEvent(ZigBeeNode node, string eventDescription, string propertyPath, object propertyValue)
        {
            OnInterfacePropertyChanged(this.GetDomain(), node.IeeeAddress.ToString(), eventDescription, propertyPath, propertyValue);
        }

        public void ControllerEvent(string eventPath, string eventPayload)
        {
            OnInterfacePropertyChanged(this.GetDomain(), "0", "ZigBee Controller", eventPath, eventPayload);
        }
        
        public ZigBeeNode GetNode(ushort nodeId)
        {
            return networkManager?.GetNode(nodeId);
        }

        internal sealed class Inclusion
        {
            private readonly HashSet<string> known;
            internal readonly TaskCompletionSource<ZigBeeNode> Completed = new TaskCompletionSource<ZigBeeNode>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            internal Inclusion(IEnumerable<string> knownAddresses)
            {
                known = new HashSet<string>(knownAddresses, StringComparer.OrdinalIgnoreCase);
            }

            internal void Observe(ZigBeeNode node)
            {
                if (node.NetworkAddress != 0 && node.IsDiscovered() && !known.Contains(node.IeeeAddress.ToString()))
                    Completed.TrySetResult(node);
            }
        }

        private ResponseStatus IncludeNode(ZigBeeNetworkManager manager)
        {
            Inclusion inclusion;
            lock (inclusionLock)
            {
                if (pendingInclusion != null) return new ResponseStatus(Status.Error, "Inclusion already in progress.");
                lock (modules)
                    inclusion = new Inclusion(manager.Nodes.Select(n => n.IeeeAddress.ToString()).Concat(modules.Select(m => m.Address)));
                pendingInclusion = inclusion;
            }

            ZigBeeNode coord = null;
            ZigBeeNode added = null;
            try
            {
                coord = manager.GetNode(0);
                if (coord == null) return new ResponseStatus(Status.Error, "Coordinator unavailable.");
                coord.PermitJoin(true);
                if (inclusion.Completed.Task.Wait(NumberOfAddAttempts * DelayBetweenAttempts))
                    added = inclusion.Completed.Task.Result;
            }
            finally
            {
                try
                {
                    if (manager == networkManager) coord?.PermitJoin(false);
                }
                finally
                {
                    lock (inclusionLock) pendingInclusion = null;
                }
            }
            if (added != null) _ = Task.Run(() => ConfigureIncludedNode(manager, added));
            return new ResponseStatus(Status.Ok, added?.IeeeAddress.ToString() ?? "");
        }

        private async Task ConfigureIncludedNode(ZigBeeNetworkManager manager, ZigBeeNode node)
        {
            try
            {
                foreach (var ep in node.GetEndpoints())
                {
                    bool load = ZigBeeBinding.IsLoadEndpoint(ep.ProfileId, ep.DeviceId);
                    foreach (var cluster in ep.GetInputClusterIds())
                    {
                        if (networkManager != manager) return;
                        if (cluster == ZclElectricalMeasurementCluster.CLUSTER_ID || cluster == ZclPowerConfigurationCluster.CLUSTER_ID)
                        {
                            bool battery = cluster == ZclPowerConfigurationCluster.CLUSTER_ID;
                            ushort attribute = battery ? ZclPowerConfigurationCluster.ATTR_BATTERYPERCENTAGEREMAINING : ZclElectricalMeasurementCluster.ATTR_ACTIVEPOWER;
                            var result = await InspectBinding(manager, node, ep.EndpointId, (ushort)cluster, true,
                                battery ? ZigBeeBinding.DefaultBatteryReporting : ZigBeeBinding.DefaultPowerReporting).ConfigureAwait(false);
                            if (manager == networkManager)
                                RouteEvent(node, "ZigBee reporting", $"ZigBeeNode.Reporting.{ep.EndpointId}.{cluster:X4}.{attribute:X4}.Configuration",
                                    result is ZigBeeBinding measurement ? measurement.Reporting : result.Message);
                        }
                        else if (cluster == ZclColorControlCluster.CLUSTER_ID && ep.EndpointId <= 240)
                        {
                            string outcome;
                            try { outcome = (await ColorCommand(node, Commands.Color_Reporting, 0, ep.EndpointId).ConfigureAwait(false)).Message; }
                            catch (Exception e) { outcome = e.Message; }
                            if (manager == networkManager)
                                RouteEvent(node, "ZigBee reporting", $"ZigBeeNode.Reporting.{ep.EndpointId}.0300.Configuration", outcome);
                        }
                    }

                    foreach (var cluster in ZigBeeBinding.RemoteCommandClusters)
                    {
                        bool reportLoad = load && cluster != ZclScenesCluster.CLUSTER_ID && ep.GetInputCluster(cluster) != null;
                        if (!reportLoad && !ZigBeeBinding.IsRemoteCommandCluster(ep, cluster)) continue;
                        if (networkManager != manager) return;
                        var result = await InspectBinding(manager, node, ep.EndpointId, cluster, true,
                            fromOutput: !reportLoad).ConfigureAwait(false);
                        if (manager == networkManager)
                            RouteEvent(node, "ZigBee binding", $"ZigBeeNode.Binding.{ep.EndpointId}.{cluster:X4}",
                                result is ZigBeeBinding binding ? binding.Outcome : result.Message);
                    }
                }
            }
            catch (Exception e) { MigService.Log.Debug($"ZigBee inclusion binding: {e.Message}"); }
        }

        private async Task<ResponseStatus> DeviceBindingTable(ZigBeeNetworkManager manager, IeeeAddress address, UnbindRequest removal)
        {
            await bindingLock.WaitAsync().ConfigureAwait(false);
            try
            {
                var node = manager?.GetNode(address);
                var coordinator = manager?.GetNode(0);
                if (manager != networkManager || node == null || node.NetworkAddress == 0 || coordinator == null)
                    return new ResponseStatus(Status.Error, "Device or coordinator unavailable.");
                var entries = await ZigBeeBinding.ReadTable(index => ZigBeeBinding.ReadPage(node, index)).ConfigureAwait(false);
                if (manager != networkManager || manager.GetNode(address) != node)
                    return new ResponseStatus(Status.Error, "Device or coordinator unavailable.");
                if (removal != null && entries.Any(entry => ZigBeeBinding.MatchesRemoval(entry, removal)))
                {
                    removal.DestinationAddress = new ZigBeeEndpointAddress(node.NetworkAddress);
                    var result = await node.SendTransaction(removal, removal).ConfigureAwait(false);
                    if (!(result?.Response is UnbindResponse reply) || (reply.Status != ZdoStatus.SUCCESS && reply.Status != ZdoStatus.NO_ENTRY))
                        return new ResponseStatus(Status.Error, $"Unbind failed: {result?.Response?.ToString() ?? "no response"}");
                    entries = await ZigBeeBinding.ReadTable(index => ZigBeeBinding.ReadPage(node, index)).ConfigureAwait(false);
                    if (manager != networkManager || manager.GetNode(address) != node)
                        return new ResponseStatus(Status.Error, "Device or coordinator unavailable.");
                    if (entries.Any(entry => ZigBeeBinding.MatchesRemoval(entry, removal)))
                        return new ResponseStatus(Status.Error, "Binding still present after unbind.");
                }
                var table = new ZigBeeBindingList(coordinator.IeeeAddress, entries);
                if (removal != null && removal.SrcAddress.Equals(address) && removal.DstAddrMode == 3 &&
                    removal.DstAddress.Equals(coordinator.IeeeAddress) && removal.DstEndpoint == 1)
                {
                    var absent = new { Endpoint = removal.SrcEndpoint, Cluster = removal.BindCluster,
                        Attribute = ZigBeeBinding.ReportingAttribute(removal.BindCluster), Bound = false,
                        Outcome = "Absent", table.VerifiedAt };
                    RouteEvent(node, "ZigBee binding", $"ZigBeeNode.Binding.{removal.SrcEndpoint}.{removal.BindCluster:X4}.LastVerified",
                        Newtonsoft.Json.JsonConvert.SerializeObject(absent));
                }
                return table;
            }
            catch (Exception e) { return new ResponseStatus(Status.Error, e.Message); }
            finally { bindingLock.Release(); }
        }

        private async Task<ResponseStatus> InspectBinding(ZigBeeNetworkManager manager, ZigBeeNode node, byte ep, ushort cluster, bool ensure,
            (ushort Min, ushort Max, short Change)? reporting = null, bool fromOutput = false)
        {
            await bindingLock.WaitAsync().ConfigureAwait(false);
            try
            {
                var coord = manager.GetNode(0);
                if (manager != networkManager || coord == null || manager.GetNode(node.IeeeAddress) != node)
                    return new ResponseStatus(Status.Error, "Device or coordinator unavailable.");
                var binding = new ZigBeeBinding(node, ep, cluster, coord.IeeeAddress, fromOutput);
                if (reporting.HasValue)
                {
                    var config = reporting.Value;
                    await binding.ConfigureReporting(config.Min, config.Max, config.Change, ensure).ConfigureAwait(false);
                }
                else await binding.Inspect(ensure).ConfigureAwait(false);
                // Unsupported battery attributes may return before the binding table was read.
                if (binding.Outcome != null && manager == networkManager && manager.GetNode(node.IeeeAddress) == node)
                {
                    binding.VerifiedAt = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                    RouteEvent(node, "ZigBee binding", $"ZigBeeNode.Binding.{ep}.{cluster:X4}.LastVerified",
                        Newtonsoft.Json.JsonConvert.SerializeObject(binding));
                }
                return binding;
            }
            catch (Exception e)
            {
                if (manager == networkManager && manager.GetNode(node.IeeeAddress) == node)
                    RouteEvent(node, "ZigBee binding", $"ZigBeeNode.Binding.{ep}.{cluster:X4}.LastFailure",
                        Newtonsoft.Json.JsonConvert.SerializeObject(new { At = DateTime.UtcNow, e.Message }));
                return new ResponseStatus(Status.Error, e.Message);
            }
            finally { bindingLock.Release(); }
        }

        private void ObserveInclusion(ZigBeeNode node)
        {
            lock (inclusionLock)
            {
                if (pendingInclusion != null && networkManager?.GetNode(node.IeeeAddress) == node)
                    pendingInclusion.Observe(node);
            }
        }

        public void AddNode(ZigBeeNode node)
        {
            if (node.LogicalType == NodeDescriptor.LogicalType.ROUTER || node.LogicalType == NodeDescriptor.LogicalType.END_DEVICE)
            {
                string address = node.IeeeAddress.ToString();
                InterfaceModule module;
                lock (modules)
                {
                    module = modules.Find(m => m.Address == address);
                    if (module == null)
                    {
                        module = new InterfaceModule { Domain = "HomeAutomation.ZigBee", Address = address, CustomData = new ZigBeeNodeData() };
                        modules.Add(module);
                    }
                }
                var data = (ZigBeeNodeData)module.CustomData;
                if (!data.DetectedType.HasValue || data.Type == ModuleTypes.Generic ||
                    String.IsNullOrEmpty(data.ManufacturerName) || String.IsNullOrEmpty(data.ModelIdentifier) ||
                    (data.DetectedType == ModuleTypes.Sensor && node.GetEndpoints().Any(ZigBeeDeviceRecognition.IsRemoteEndpoint)))
                {
                    ControllerEvent("Controller.Status", "Added node " + node.IeeeAddress);
                    // get manufacturer name and model identifier
                    RefreshNodeInfo(node, data, true).GetAwaiter().GetResult();
                }
                else if (data.DetectedType == ModuleTypes.Sensor || data.DetectedType == ModuleTypes.DoorWindow)
                {
                    foreach (var endpoint in node.GetEndpoints())
                        _ = ReadMissingZoneType(endpoint);
                    if (UpdateDetectedType(node, data)) OnInterfaceModulesChanged(this.GetDomain());
                }
                ObserveInclusion(node);
            }
        }

        public void RemoveNode(ZigBeeNode node)
        {
            int removed;
            lock (modules) removed = modules.RemoveAll(m => m.Address == node.IeeeAddress.ToString());
            if (removed > 0)
            {
                ControllerEvent("Controller.Status", "Removed node " + node.IeeeAddress);
                OnInterfaceModulesChanged(this.GetDomain());
                lastRemovedNode = node.IeeeAddress.ToString();
            }
        }

        public void UpdateNode(ZigBeeNode node)
        {
            ObserveInclusion(node);
        }

        public void UpdateModules()
        {
            SerializeModules(ZigBeeModulesDb, modules);
        }

        private void SerializeModules(string fileName, List<InterfaceModule> list) {
            lock (this)
            {
                try
                {
                    XmlAttributeOverrides overrides = new XmlAttributeOverrides();
                    XmlAttributes attribs = new XmlAttributes();
                    attribs.Xmlns = false;
                    attribs.XmlElements.Add(new XmlElementAttribute("CustomData", typeof(ZigBeeNodeData)));
                    overrides.Add(typeof(InterfaceModule), "CustomData", attribs);
                    var serializer = new XmlSerializer(typeof(List<InterfaceModule>), overrides);
                    XmlWriterSettings settings = new XmlWriterSettings
                    {
                        Indent = true,
                        OmitXmlDeclaration = true
                    };
                    var emptyNamespaces = new XmlSerializerNamespaces(new[] { XmlQualifiedName.Empty });
                    using (XmlWriter xmlWriter = XmlWriter.Create(GetDbFullPath(fileName), settings))
                    {
                        serializer.Serialize(xmlWriter, list, emptyNamespaces); 
                    }
                }
                catch (Exception e)
                {
                    Console.WriteLine(e);
                }
            }
        }
        private void DeserializeModules(string fileName, List<InterfaceModule> list) {
            try
            {
                fileName = GetDbFullPath(fileName);
                if (File.Exists(fileName))
                {
                    XmlAttributeOverrides overrides = new XmlAttributeOverrides();
                    XmlAttributes attribs = new XmlAttributes();
                    attribs.XmlElements.Add(new XmlElementAttribute("CustomData", typeof(ZigBeeNodeData)));
                    overrides.Add(typeof(InterfaceModule), "CustomData", attribs);
                    var serializer = new XmlSerializer(typeof(List<InterfaceModule>), overrides);
                    using (var stream = File.OpenRead(fileName))
                    {
                        var other = (List<InterfaceModule>)(serializer.Deserialize(stream));
                        list.Clear();
                        list.AddRange(other);
                    }
                }
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
            }
        }

        private CancellationTokenSource _updateModulesTokenSource;
        protected virtual void OnInterfaceModulesChanged(string domain)
        {
            if (_updateModulesTokenSource != null)
            {
                _updateModulesTokenSource.Cancel();
            }
            _updateModulesTokenSource = new CancellationTokenSource();
            new Thread((token) =>
            {
                Thread.Sleep(500);
                if (((CancellationToken)token).IsCancellationRequested)
                {
                    return;
                }
                if (InterfaceModulesChanged != null)
                {
                    var args = new InterfaceModulesChangedEventArgs(domain);
                    InterfaceModulesChanged(this, args);
                }
                UpdateModules();
            }).Start(_updateModulesTokenSource.Token);
        }
        protected virtual void OnInterfacePropertyChanged(string domain, string source, string description, string propertyPath, object propertyValue)
        {
            if (InterfacePropertyChanged != null)
            {
                var args = new InterfacePropertyChangedEventArgs(domain, source, description, propertyPath, propertyValue);
                new Thread(() =>
                {
                    InterfacePropertyChanged(this, args);
                }).Start();
            }
        }

        private static string GetDbFullPath(string file = "")
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data", "mig", "zigbee");
            Directory.CreateDirectory(path);
            return !String.IsNullOrEmpty(file) ? Path.Combine(path, file) : path;
        }

        private void SoftReset()
        {
            if (networkManager != null)
            {
                networkManager.Nodes.ForEach((n) => networkManager.RemoveNode(n));
                networkManager.DatabaseManager.Clear();
            }
            // delete zigbee modules database
            var fileName = GetDbFullPath(ZigBeeModulesDb);
            if (File.Exists(fileName)) {
                File.Delete(fileName);
            }
            Connect();
        }

        private Task<CommandResult> SetLevel(ZigBeeEndpointAddress endpointAddress, double level, ushort transition)
        {
            var cmd = new MoveToLevelWithOnOffCommand()
            {
                Level = (byte)Math.Round(Math.Max(0, Math.Min(1, level)) * 254),
                TransitionTime = transition
            };
            return networkManager.Send(endpointAddress, cmd);
        }
        private Task<CommandResult> SetColorHsb(ZigBeeEndpointAddress endpointAddress, double h, double s, ushort transition)
        {
            var rgb = ColorHelper.HSVToRGB(new ColorHelper.HSV(h, s, 1));
            CieColor xyY = ColorConverter.RgbToCie(rgb.R, rgb.G, rgb.B);
            MoveToColorCommand cmd = new MoveToColorCommand()
            {
                ColorX = xyY.X,
                ColorY = xyY.Y,
                TransitionTime = transition
            };
            return networkManager.Send(endpointAddress, cmd);
        }

        private static ZigBeeEndpoint PrimaryColorEndpoint(ZigBeeNode node) =>
            node.GetEndpoints().Where(ep => ep.EndpointId <= 240 && ep.GetInputCluster(ZclColorControlCluster.CLUSTER_ID) != null)
                .OrderBy(ep => ep.EndpointId).FirstOrDefault();

        private static ZigBeeEndpoint PrimaryThermostatEndpoint(ZigBeeNode node) =>
            node.GetEndpoints().Where(ep => ep.EndpointId > 0 && ep.EndpointId <= 240 &&
                ep.GetInputClusterIds().Contains(ZclThermostatCluster.CLUSTER_ID)).OrderBy(ep => ep.EndpointId).FirstOrDefault();

        private ZigBeeThermostat ThermostatFor(ZigBeeNode node, ZigBeeEndpoint endpoint)
        {
            return thermostats.GetValue(endpoint.GetInputCluster(ZclThermostatCluster.CLUSTER_ID),
                cluster => new ZigBeeThermostat(cluster, (path, value) => RouteEvent(node, "ZigBee Node",
                    endpoint.EndpointId == PrimaryThermostatEndpoint(node)?.EndpointId ? path : path + "." + endpoint.EndpointId, value)));
        }

        private static ZigBeeEndpoint CommandEndpoint(ZigBeeNode node, int id)
        {
            var primary = PrimaryColorEndpoint(node);
            return primary != null && primary.GetInputClusterIds().Contains(id) ? primary :
                node.GetEndpoints().FirstOrDefault(ep => ep.GetInputClusterIds().Contains(id));
        }

        private static ZclCluster LightStateCluster(ZigBeeNode node, ZigBeeEndpoint ep)
        {
            var color = ep.GetInputCluster(ZclColorControlCluster.CLUSTER_ID);
            if (color != null || PrimaryColorEndpoint(node) == null) return color;
            // An auxiliary dimmer on a color node has its own suffixed level.
            return ep.GetInputCluster(ZclLevelControlCluster.CLUSTER_ID) ?? ep.GetInputCluster(ZclOnOffCluster.CLUSTER_ID);
        }

        private void PublishColor(ZigBeeNode node, ZigBeeEndpoint ep, string key, object value)
        {
            bool primary = ep.EndpointId == PrimaryColorEndpoint(node)?.EndpointId;
            if (primary && key == ModuleEvents.Status_Level &&
                modules.Find(m => m.Address == node.IeeeAddress.ToString())?.CustomData is ZigBeeNodeData data)
                data.SetLevelWithOnOff((double)value);
            RouteEvent(node, "ZigBee Node", primary ? key : key + "." + ep.EndpointId, value);
        }

        private ZigBeeColor ColorFor(ZigBeeEndpoint ep, ZclCluster cluster) =>
            colors.GetValue(cluster, c => new ZigBeeColor(ep,
                () => networkManager?.GetNode(ep.Node.IeeeAddress)?.GetEndpoint(ep.EndpointId) == ep));

        private async Task<ResponseStatus> ControlColorLight(ZigBeeNode node, ZigBeeEndpoint ep, ZclCluster cluster,
            ZigBeeNodeData data, Commands command, MigInterfaceCommand request)
        {
            var state = ColorFor(ep, cluster);
            double? expectedLevel = null;
            var address = ep.GetEndpointAddress();
            ushort transition = 0;
            Func<Task<CommandResult>> send;
            switch (command)
            {
                case Commands.Control_On: send = () => networkManager.Send(address, new OnCommand()); break;
                case Commands.Control_Off: send = () => networkManager.Send(address, new OffCommand()); break;
                case Commands.Control_Toggle: send = () => networkManager.Send(address, new ToggleCommand()); break;
                case Commands.Control_Level:
                    if (!int.TryParse(request.GetOption(0), out int percent) || percent < 0 || percent > 100)
                        return new ResponseStatus(Status.Error, "Expected a level between 0 and 100.");
                    transition = data.Transition;
                    expectedLevel = percent / 100d;
                    send = () => SetLevel(address, percent / 100d, transition);
                    break;
                case Commands.Control_ColorHsb:
                    var parts = request.GetOption(0).Split(',');
                    if (parts.Length < 3 || parts.Length > 4) return new ResponseStatus(Status.Error, "Expected H,S,B[,transition].");
                    var channels = parts.Select(s => double.Parse(s, CultureInfo.InvariantCulture)).ToArray();
                    if (channels.Take(3).Any(v => !(v >= 0 && v <= 1)))
                        return new ResponseStatus(Status.Error, "HSB channels must be between 0 and 1.");
                    transition = channels.Length == 4 ? checked((ushort)(channels[3] * 10)) : (ushort)4;
                    data.Transition = transition;
                    expectedLevel = channels[2];
                    send = async () =>
                    {
                        if (ep.GetInputCluster(ZclLevelControlCluster.CLUSTER_ID) != null && !state.MatchesLevel(channels[2]))
                        {
                            var levelReply = await SetLevel(address, channels[2], transition).ConfigureAwait(false);
                            if (levelReply?.Response is DefaultResponse levelError && levelError.StatusCode != ZclStatus.SUCCESS)
                                return levelReply;
                        }
                        return await SetColorHsb(address, channels[0] * 360, channels[1], transition).ConfigureAwait(false);
                    };
                    break;
                default: return new ResponseStatus(Status.Error, "Unsupported light command.");
            }
            void Publish(string key, object value) => PublishColor(node, ep, key, value);
            int revision = state.BeginControl(command, out int powerVersion, out int levelVersion, expectedLevel);
            CommandResult result;
            try { result = await send().ConfigureAwait(false); }
            catch { state.EndControl(revision); throw; }
            if (result != null && !result.IsError())
                state.PublishExpected(revision, powerVersion, levelVersion, command, expectedLevel,
                    ep.EndpointId == PrimaryColorEndpoint(node)?.EndpointId ? data : null, Publish);
            // Keep long fades off the caller's thread. Reports during the transition still update HG.
            _ = ReadAfterTransition();
            return result?.Response is DefaultResponse reply && reply.StatusCode != ZclStatus.SUCCESS
                ? new ResponseStatus(Status.Error, reply.StatusCode.ToString()) : new ResponseStatus(Status.Ok);

            async Task ReadAfterTransition()
            {
                try
                {
                    if ((command == Commands.Control_On || command == Commands.Control_Off || command == Commands.Control_Toggle)
                        && ep.GetInputCluster(ZclLevelControlCluster.CLUSTER_ID) != null)
                    {
                        await state.ConfirmPowerChange(revision, Publish)
                            .ConfigureAwait(false);
                        return;
                    }
                    if (transition > 0) await Task.Delay(transition * 100).ConfigureAwait(false);
                    if (networkManager?.GetNode(node.IeeeAddress) != node) return;
                    await state.RefreshLevel(Publish, true, command == Commands.Control_Level, control: revision).ConfigureAwait(false);
                    if (command == Commands.Control_ColorHsb)
                        await state.Read(cluster, false, Publish, control: revision).ConfigureAwait(false);
                }
                catch (Exception e) { MigService.Log.Debug($"Could not refresh ZigBee light {address}: {e.Message}"); }
                finally { state.EndControl(revision); }
            }
        }

        private async Task<ResponseStatus> ColorCommand(ZigBeeNode node, Commands command, int kelvin, byte endpointId)
        {
            var manager = networkManager;
            foreach (var ep in node.GetEndpoints().Where(e => e.EndpointId <= 240 && (endpointId == 0 || e.EndpointId == endpointId))
                         .OrderBy(e => e.EndpointId))
            {
                var cluster = ep.GetInputCluster(ZclColorControlCluster.CLUSTER_ID);
                if (cluster == null) continue;
                var color = ColorFor(ep, cluster);
                void Publish(string key, object v) => PublishColor(node, ep, key, v);
                if (command == Commands.Color_Get)
                {
                    await color.RefreshLevel(Publish, true).ConfigureAwait(false);
                    return await color.Read(cluster, true, Publish).ConfigureAwait(false)
                        ? new ResponseStatus(Status.Ok) : new ResponseStatus(Status.Error, "No current color received.");
                }
                if (!color.Capabilities.HasValue)
                    await color.Read(cluster, true, Publish).ConfigureAwait(false);
                ZigBeeDeviceRecognition.Classify(ep, color.Capabilities, out var support);
                if (command == Commands.Color_Reporting)
                {
                    if (support != "Color" && support != "ColorTemperature" && support != "ColorAndTemperature") continue;
                    await bindingLock.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        var coord = manager.GetNode(0);
                        if (manager != networkManager || coord == null || manager.GetNode(node.IeeeAddress) != node)
                            return new ResponseStatus(Status.Error, "Device or coordinator unavailable.");
                        var binding = new ZigBeeBinding(node, ep.EndpointId, ZclColorControlCluster.CLUSTER_ID, coord.IeeeAddress);
                        await binding.Inspect(true, false).ConfigureAwait(false);
                        return await color.ConfigureReporting(cluster, support).ConfigureAwait(false);
                    }
                    catch (Exception e) { return new ResponseStatus(Status.Error, e.Message); }
                    finally { bindingLock.Release(); }
                }
                if (support != "ColorTemperature" && support != "ColorAndTemperature") continue;
                if (!color.TryConvertKelvin(kelvin, out ushort mireds))
                    return new ResponseStatus(Status.Error, "Color temperature outside the endpoint range.");
                var result = await manager.Send(ep.GetEndpointAddress(), new MoveToColorTemperatureCommand {
                    ColorTemperature = mireds, TransitionTime = 4
                }).ConfigureAwait(false);
                if (result?.Response is DefaultResponse reply && reply.StatusCode != ZclStatus.SUCCESS)
                    return new ResponseStatus(Status.Error, $"Color temperature: {reply.StatusCode}");
                // Read once after the transition, also for devices without unsolicited reporting.
                await Task.Delay(400).ConfigureAwait(false);
                await color.RefreshLevel(Publish, true).ConfigureAwait(false);
                bool confirmed = await color.Read(cluster, false, Publish, mireds).ConfigureAwait(false);
                return result?.IsSuccess() == true || confirmed ? new ResponseStatus(Status.Ok)
                    : new ResponseStatus(Status.Error, "Color temperature unconfirmed.");
            }
            return new ResponseStatus(Status.Error, "No compatible color endpoint.");
        }

        private async Task RefreshNodeInfo(ZigBeeNode node, ZigBeeNodeData data, bool added = false)
        {
            bool changed = false;
            try
            {
                bool readBasic = !added || String.IsNullOrEmpty(data.ManufacturerName) || String.IsNullOrEmpty(data.ModelIdentifier);
                changed = await QueryNodeData(node, data, readBasic).ConfigureAwait(false);
            }
            catch (Exception e) { MigService.Log.Debug($"ZigBee discovery for {node.IeeeAddress}: {e.Message}"); }
            if (added || changed) OnInterfaceModulesChanged(this.GetDomain());
        }

        internal async Task<bool> QueryNodeData(ZigBeeNode node, ZigBeeNodeData data, bool readBasic = true)
        {
            OnInterfacePropertyChanged(this.GetDomain(), node.IeeeAddress.ToString(), "ZigBee Node", EventPath_Endpoints, node.GetEndpoints().Count);
            var detected = ModuleTypes.Generic;
            int bestRank = 0, bestEndpoint = int.MaxValue;
            int ec = 0;
            foreach (var endpoint in node.GetEndpoints())
            {
                string prefix = $"{EventPath_Endpoints}.{ec}";
                _ = ReadMissingZoneType(endpoint);
                RouteEvent(node, "ZigBee Node", prefix + ".ID", endpoint.EndpointId);
                var commandClusters = ZigBeeBinding.RemoteCommandClusters.Where(id => ZigBeeBinding.IsRemoteCommandCluster(endpoint, id));
                RouteEvent(node, "ZigBee Node", prefix + ".CommandClusters", string.Join(",", commandClusters));
                ZigBeeColor color = null;
                var colorCluster = endpoint.GetInputCluster(ZclColorControlCluster.CLUSTER_ID);
                if (colorCluster != null && endpoint.EndpointId != 242)
                {
                    color = ColorFor(endpoint, colorCluster);
                    void Publish(string key, object value) => PublishColor(node, endpoint, key, value);
                    if (await color.Read(colorCluster, true, Publish).ConfigureAwait(false))
                        await color.RefreshLevel(Publish).ConfigureAwait(false);
                    if (color.MinMireds.HasValue) RouteEvent(node, "ZigBee Node", prefix + ".MaxKelvin", ZigBeeColor.Kelvin(color.MinMireds.Value));
                    if (color.MaxMireds.HasValue) RouteEvent(node, "ZigBee Node", prefix + ".MinKelvin", ZigBeeColor.Kelvin(color.MaxMireds.Value));
                }
                var kind = ZigBeeDeviceRecognition.Classify(endpoint, color?.Capabilities, out string colorSupport);
                if (kind == ModuleTypes.Thermostat)
                    await ThermostatFor(node, endpoint).Control(Commands.Basic_Get).ConfigureAwait(false);
                if (colorSupport != null)
                    RouteEvent(node, "ZigBee Node", prefix + ".ColorSupport", colorSupport);
                // A thermostat can also expose a relay. Prefer its thermostat widget,
                // then a declared load, another controllable endpoint, or a sensor.
                int rank = ZigBeeDeviceRecognition.Priority(endpoint, kind);
                if (rank > bestRank || (rank == bestRank && endpoint.EndpointId < bestEndpoint))
                {
                    detected = kind;
                    bestRank = rank;
                    bestEndpoint = endpoint.EndpointId;
                }
                foreach (var clusterId in endpoint.GetInputClusterIds())
                {
                    var clusterName = endpoint.GetInputCluster(clusterId)
                        .GetClusterName();
                    OnInterfacePropertyChanged(this.GetDomain(), node.IeeeAddress.ToString(), "ZigBee Node", $"{EventPath_Endpoints}.{ec}.{clusterId}", clusterName);
                }
                ec++;
            }
            bool updateModules = node.IsDiscovered() && UpdateDetectedType(node, data, detected);
            if (readBasic)
            {
                var cluster = node.GetEndpoints().Select(ep => ep.GetInputCluster(ZclBasicCluster.CLUSTER_ID)).FirstOrDefault(c => c != null);
                if (cluster != null)
                {
                    string manufacturerName = (string)(await cluster.ReadAttributeValue(ZclBasicCluster.ATTR_MANUFACTURERNAME));
                    if (manufacturerName != null)
                    {
                        data.ManufacturerName = manufacturerName;
                        OnInterfacePropertyChanged(this.GetDomain(), node.IeeeAddress.ToString(), "ZigBee Node", EventPath_ManufacturerName, manufacturerName);
                    }
                    string modelIdentifier = (string)(await cluster.ReadAttributeValue(ZclBasicCluster.ATTR_MODELIDENTIFIER));
                    if (modelIdentifier != null)
                    {
                        data.ModelIdentifier = modelIdentifier;
                        OnInterfacePropertyChanged(this.GetDomain(), node.IeeeAddress.ToString(), "ZigBee Node", EventPath_ModelIdentifier, modelIdentifier);
                    }
                    var genericDeviceType = (await cluster.ReadAttributeValue(ZclBasicCluster.ATTR_GENERICDEVICETYPE));
                    if (genericDeviceType != null)
                    {
                        OnInterfacePropertyChanged(this.GetDomain(), node.IeeeAddress.ToString(), "ZigBee Node", EventPath_GenericDeviceType, genericDeviceType);
                    }
                    updateModules |= manufacturerName != null || modelIdentifier != null || genericDeviceType != null;
                }
            }
            foreach (var endpoint in node.GetEndpoints()) RefreshZoneProperty(endpoint);
            return updateModules;
        }

        private async Task<bool> ReadClusterLevelData(ZigBeeNode node, ZigBeeNodeData nodeData)
        {
            var endpoint = CommandEndpoint(node, ZclOnOffCluster.CLUSTER_ID) ?? CommandEndpoint(node, ZclLevelControlCluster.CLUSTER_ID);
            if (endpoint == null) return false;
            var color = LightStateCluster(node, endpoint);
            if (color != null)
                return await ColorFor(endpoint, color).RefreshLevel((k,v) => PublishColor(node, endpoint, k, v),
                    true, true).ConfigureAwait(false);
            var address = node.IeeeAddress.ToString();
            var onOff = endpoint.GetInputCluster(ZclOnOffCluster.CLUSTER_ID);
            var level = endpoint.GetInputCluster(ZclLevelControlCluster.CLUSTER_ID);
            var on = onOff == null ? null : await onOff.ReadAttributeValue(ZclOnOffCluster.ATTR_ONOFF).ConfigureAwait(false);
            if (!(on is false) && level != null)
            {
                if (on is true) nodeData?.SetOnOff(true);
                var value = await level.ReadAttributeValue(ZclLevelControlCluster.ATTR_CURRENTLEVEL).ConfigureAwait(false);
                if (value is byte current && current < byte.MaxValue)
                {
                    ReportAttribute(address, ZclLevelControlCluster.CLUSTER_ID, ZclLevelControlCluster.ATTR_CURRENTLEVEL, current);
                    return true;
                }
            }
            if (!(on is bool)) return false;
            ReportAttribute(address, ZclOnOffCluster.CLUSTER_ID, ZclOnOffCluster.ATTR_ONOFF, on);
            return true;
        }

        private ZigBeeMeasurements MeasurementsFor(ZigBeeNode node, ZigBeeEndpoint endpoint, ZclCluster cluster)
        {
            return measurements.GetValue(cluster, key =>
            {
                // HG exposes one module per IEEE address. Keep additional metering
                // endpoints separate while retaining the standard path for the first.
                ushort id = key.GetClusterId();
                int first = node.GetEndpoints().Where(ep => ep.GetInputCluster(id) != null).Min(ep => ep.EndpointId);
                string suffix = endpoint.EndpointId == first ? "" : "." + endpoint.EndpointId;
                return new ZigBeeMeasurements(id, key.ReadAttributes,
                    (path, value) => RouteEvent(node, "ZigBee Node", path + suffix, value));
            });
        }

        private async Task<ResponseStatus> ReadMeasurements(ZigBeeNode node, Commands command)
        {
            var clusterIds = command == Commands.Battery_Get
                ? new[] { ZclPowerConfigurationCluster.CLUSTER_ID }
                : new[] { ZclElectricalMeasurementCluster.CLUSTER_ID, ZclMeteringCluster.CLUSTER_ID };
            bool supported = false, published = false;
            foreach (var endpoint in node.GetEndpoints())
            {
                foreach (var id in clusterIds)
                {
                    var cluster = endpoint.GetInputCluster(id);
                    if (cluster == null) continue;
                    supported = true;
                    try
                    {
                        published |= await MeasurementsFor(node, endpoint, cluster).ReadAsync().ConfigureAwait(false);
                    }
                    catch (Exception e)
                    {
                        MigService.Log.Debug($"Could not read ZigBee measurements from {endpoint.GetEndpointAddress()}: {e.Message}");
                    }
                }
            }
            if (published) return new ResponseStatus(Status.Ok);
            return new ResponseStatus(Status.Error, supported ? "No valid measurement received." : "Measurement cluster not supported.");
        }

        private static string RemoteAction(ZigBeeCommand command)
        {
            string Direction(byte mode, string up, string down) =>
                mode == 0 ? up : mode == 1 ? down : null;

            switch (command)
            {
                case OnCommand _:
                    return "On";
                case OffCommand _:
                case OffWithEffectCommand _:
                    return "Off";
                case ToggleCommand _:
                    return "Toggle";
                case StepCommand step:
                    return Direction(step.StepMode, "BrightnessUp", "BrightnessDown");
                case StepWithOnOffCommand stepWithOnOff:
                    return Direction(stepWithOnOff.StepMode, "BrightnessUp", "BrightnessDown");
                case MoveCommand move:
                    return Direction(move.MoveMode, "BrightnessMoveUp", "BrightnessMoveDown");
                case MoveWithOnOffCommand moveWithOnOff:
                    return Direction(moveWithOnOff.MoveMode, "BrightnessMoveUp", "BrightnessMoveDown");
                case StopCommand _:
                case StopWithOnOffCommand _:
                    return "BrightnessStop";
                case RecallSceneCommand scene:
                    return FormattableString.Invariant($"RecallScene/{scene.GroupId}/{scene.SceneId}");
                default:
                    return null;
            }
        }

        internal void ReceiveReport(string address, ZigBeeCommand command, ZigBeeNode sourceNode = null)
        {
            var zoneEndpoint = command.ClusterId == ZclIasZoneCluster.CLUSTER_ID && command.SourceAddress is ZigBeeEndpointAddress sourceAddress
                ? sourceNode?.GetEndpoint(sourceAddress.Endpoint) : null;
            string action = RemoteAction(command);
            if (action != null)
                OnInterfacePropertyChanged(this.GetDomain(), address, "ZigBee Remote", ModuleEvents.Receiver_Action, action);
            else if (command is ZoneStatusChangeNotificationCommand zone && command.ClusterId == ZclIasZoneCluster.CLUSTER_ID)
                ReportZoneStatus(address, zoneEndpoint, zone.ZoneStatus);
            else if (command is ZoneEnrollRequestCommand enroll && zoneEndpoint != null)
                RememberZoneType(zoneEndpoint, enroll.ZoneType);
            else if (command is ReadAttributesResponse read && zoneEndpoint != null && read.Records != null)
            {
                foreach (var record in read.Records)
                    if (record.Status == ZclStatus.SUCCESS && record.AttributeIdentifier == ZclIasZoneCluster.ATTR_ZONETYPE)
                        RememberZoneType(zoneEndpoint, record.AttributeValue);
            }
            else if (command is ReportAttributesCommand attributes && attributes.Reports != null)
            {
                // A single report can carry both attributes in either order.
                if (zoneEndpoint != null)
                    foreach (var report in attributes.Reports.Where(r => r.AttributeIdentifier == ZclIasZoneCluster.ATTR_ZONETYPE))
                        RememberZoneType(zoneEndpoint, report.AttributeValue);
                if (command.ClusterId == ZclThermostatCluster.CLUSTER_ID && command.SourceAddress is ZigBeeEndpointAddress thermostatSource)
                {
                    var ep = sourceNode?.GetEndpoint(thermostatSource.Endpoint);
                    if (ep != null && ep.EndpointId <= 240 && ep.GetInputCluster(command.ClusterId) != null)
                        ThermostatFor(sourceNode, ep).Report(attributes.Reports);
                    return;
                }
                if (command.ClusterId == ZclColorControlCluster.CLUSTER_ID && command.SourceAddress is ZigBeeEndpointAddress colorSource)
                {
                    var ep = sourceNode?.GetEndpoint(colorSource.Endpoint);
                    var cluster = ep?.GetInputCluster(command.ClusterId);
                    if (cluster != null)
                    {
                        var state = ColorFor(ep, cluster);
                        void Publish(string key, object value) => PublishColor(sourceNode, ep, key, value);
                        if (state.Apply(attributes.Reports.Select(r => (r.AttributeIdentifier, r.AttributeValue)), Publish))
                            _ = state.RefreshLevel(Publish);
                    }
                    return;
                }
                if (ZigBeeMeasurements.Supports(command.ClusterId))
                {
                    if (command.SourceAddress is ZigBeeEndpointAddress source)
                    {
                        var endpoint = sourceNode?.GetEndpoint(source.Endpoint);
                        var cluster = endpoint?.GetInputCluster(command.ClusterId);
                        if (cluster != null)
                        {
                            foreach (var report in attributes.Reports.Where(r =>
                                (command.ClusterId == ZclElectricalMeasurementCluster.CLUSTER_ID &&
                                 r.AttributeIdentifier == ZclElectricalMeasurementCluster.ATTR_ACTIVEPOWER && r.AttributeValue is short watts && watts != short.MinValue) ||
                                (command.ClusterId == ZclPowerConfigurationCluster.CLUSTER_ID &&
                                 r.AttributeIdentifier == ZclPowerConfigurationCluster.ATTR_BATTERYPERCENTAGEREMAINING && r.AttributeValue is byte percent && percent <= 200)))
                                OnInterfacePropertyChanged(this.GetDomain(), address, "ZigBee reporting",
                                    $"ZigBeeNode.Reporting.{endpoint.EndpointId}.{command.ClusterId:X4}.{report.AttributeIdentifier:X4}.LastReport",
                                    DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                            _ = MeasurementsFor(sourceNode, endpoint, cluster).ReportAsync(attributes.Reports);
                        }
                    }
                    return;
                }
                if ((command.ClusterId == ZclOnOffCluster.CLUSTER_ID || command.ClusterId == ZclLevelControlCluster.CLUSTER_ID)
                    && command.SourceAddress is ZigBeeEndpointAddress lightSource)
                {
                    var lightEndpoint = sourceNode?.GetEndpoint(lightSource.Endpoint);
                    var stateCluster = lightEndpoint == null ? null : LightStateCluster(sourceNode, lightEndpoint);
                    if (stateCluster != null)
                    {
                        var state = ColorFor(lightEndpoint, stateCluster);
                        void Publish(string key, object value) => PublishColor(sourceNode, lightEndpoint, key, value);
                        foreach (var report in attributes.Reports.Where(r => r.AttributeIdentifier == 0))
                            if (state.ObserveLevel(command.ClusterId, report.AttributeValue, Publish))
                                _ = state.RefreshLevel(Publish, fetchMissingColor: true);
                        return;
                    }
                }
                foreach (var report in attributes.Reports)
                    ReportAttribute(address, command.ClusterId, report.AttributeIdentifier, report.AttributeValue, zoneEndpoint);
            }
        }

        private void ReportAttribute(string address, ushort cluster, ushort attribute, object value, ZigBeeEndpoint zoneEndpoint = null)
        {
            void Publish(string path, object reading) => OnInterfacePropertyChanged(this.GetDomain(), address, "ZigBee Node", path, reading);
            switch (cluster)
            {
                case ZclTemperatureMeasurementCluster.CLUSTER_ID when attribute == ZclTemperatureMeasurementCluster.ATTR_MEASUREDVALUE && value is short temperature && temperature >= -27315:
                    Publish(ModuleEvents.Sensor_Temperature, temperature / 100D);
                    break;
                case ZclRelativeHumidityMeasurementCluster.CLUSTER_ID when attribute == ZclRelativeHumidityMeasurementCluster.ATTR_MEASUREDVALUE && value is ushort humidity && humidity <= 10000:
                    Publish(ModuleEvents.Sensor_Humidity, humidity / 100D);
                    break;
                case ZclIlluminanceMeasurementCluster.CLUSTER_ID when attribute == ZclIlluminanceMeasurementCluster.ATTR_MEASUREDVALUE && value is ushort measured && measured != ushort.MaxValue:
                    Publish(ModuleEvents.Sensor_Luminance, measured == 0 ? 0D : Math.Pow(10, (measured - 1) / 10000D));
                    break;
                case ZclIlluminanceLevelSensingCluster.CLUSTER_ID when attribute == ZclIlluminanceLevelSensingCluster.ATTR_LEVELSTATUS && value is byte status && status <= 2:
                    Publish("ZigBeeNode.IlluminanceLevelStatus", status);
                    break;
                case ZclOccupancySensingCluster.CLUSTER_ID when attribute == ZclOccupancySensingCluster.ATTR_OCCUPANCY && value is byte occupancy:
                    Publish(ModuleEvents.Sensor_MotionDetect, occupancy & 1);
                    break;
                case ZclIasZoneCluster.CLUSTER_ID when attribute == ZclIasZoneCluster.ATTR_ZONESTATUS && value is ushort zone:
                    ReportZoneStatus(address, zoneEndpoint, zone);
                    break;
                case ZclOnOffCluster.CLUSTER_ID when attribute == ZclOnOffCluster.ATTR_ONOFF && value is bool on:
                    var switchData = modules.Find(m => m.Address == address)?.CustomData as ZigBeeNodeData;
                    switchData?.SetOnOff(on);
                    Publish(ModuleEvents.Status_Level, switchData?.Level ?? (on ? 1D : 0D));
                    break;
                case ZclLevelControlCluster.CLUSTER_ID when attribute == ZclLevelControlCluster.ATTR_CURRENTLEVEL && value is byte level && level != byte.MaxValue:
                    var dimmerData = modules.Find(m => m.Address == address)?.CustomData as ZigBeeNodeData;
                    double brightness = level / 254D;
                    if (dimmerData == null || dimmerData.ApplyReportedLevel(brightness))
                        Publish(ModuleEvents.Status_Level, brightness);
                    break;
            }
        }

        private static ushort? CachedZoneType(ZclAttribute attribute)
        {
            // ZigBeeNet can restore a never-read enum as zero when normalizing its JSON cache.
            if (attribute != null && attribute.LastReportTime != default &&
                attribute.LastValue is ushort type && type != ushort.MaxValue) return type;
            return null;
        }

        private bool UpdateDetectedType(ZigBeeNode node, ZigBeeNodeData data, ModuleTypes? descriptorType = null)
        {
            lock (data)
            {
                // A late IAS read can refine a sensor but cannot replace a thermostat or a load.
                if (!descriptorType.HasValue && data.DetectedType != ModuleTypes.Sensor && data.DetectedType != ModuleTypes.DoorWindow)
                    return false;
                var detected = descriptorType ?? ModuleTypes.Sensor;
                if (detected == ModuleTypes.Sensor)
                {
                    var zones = node.GetEndpoints().Where(ep => ep.EndpointId <= 240 && ep.ProfileId != 0xA1E0)
                        .Select(ep => ep.GetInputCluster(ZclIasZoneCluster.CLUSTER_ID)).Where(cluster => cluster != null)
                        .Select(cluster => CachedZoneType(cluster.GetAttribute(ZclIasZoneCluster.ATTR_ZONETYPE))).ToArray();
                    if (zones.Contains((ushort)IasZoneTypeEnum.CONTACT_SWITCH) ||
                        (data.DetectedType == ModuleTypes.DoorWindow && zones.Contains(null)))
                        detected = ModuleTypes.DoorWindow;
                }
                bool changed = data.DetectedType != detected;
                if (descriptorType.HasValue || changed)
                    RouteEvent(node, "ZigBee Node", "ZigBeeNode.DetectedType", detected.ToString());
                // Older saved modules have no record of how their type was chosen.
                if (data.TypeDetectedAutomatically && data.Type != data.DetectedType)
                {
                    data.TypeDetectedAutomatically = false;
                    changed = true;
                }
                if (detected != ModuleTypes.Generic && (data.Type == ModuleTypes.Generic || data.TypeDetectedAutomatically))
                {
                    changed |= data.Type != detected;
                    data.Type = detected;
                    data.TypeDetectedAutomatically = true;
                }
                data.DetectedType = detected;
                return changed;
            }
        }

        private async Task ReadMissingZoneType(ZigBeeEndpoint endpoint)
        {
            if (networkManager?.NetworkState != ZigBeeNetworkState.ONLINE) return;
            var attribute = endpoint.GetInputCluster(ZclIasZoneCluster.CLUSTER_ID)?.GetAttribute(ZclIasZoneCluster.ATTR_ZONETYPE);
            if (attribute == null || CachedZoneType(attribute).HasValue ||
                !iasZones.GetValue(endpoint.Node, _ => new ZigBeeIasZones()).CanRequestType(endpoint.EndpointId)) return;
            try
            {
                var value = await attribute.ReadValue(0).ConfigureAwait(false);
                if (networkManager?.GetNode(endpoint.Node.IeeeAddress)?.GetEndpoint(endpoint.EndpointId) == endpoint)
                    RememberZoneType(endpoint, value);
            }
            catch (Exception e) { MigService.Log.Debug($"ZigBee IAS zone type for {endpoint.GetEndpointAddress()}: {e.Message}"); }
        }

        private void RememberZoneType(ZigBeeEndpoint endpoint, object value)
        {
            var attribute = endpoint.GetInputCluster(ZclIasZoneCluster.CLUSTER_ID)?.GetAttribute(ZclIasZoneCluster.ATTR_ZONETYPE);
            if (attribute == null || !(value is ushort type) || type == ushort.MaxValue) return;
            if (CachedZoneType(attribute) != type)
            {
                attribute.UpdateValue(type);
                networkManager?.DatabaseManager.NodeUpdated(endpoint.Node);
            }
            RefreshZoneProperty(endpoint);
            var address = endpoint.GetIeeeAddress().ToString();
            ZigBeeNodeData data;
            lock (modules) data = modules.Find(m => m.Address == address)?.CustomData as ZigBeeNodeData;
            if (data != null && UpdateDetectedType(endpoint.Node, data)) OnInterfaceModulesChanged(this.GetDomain());
        }

        private void RefreshZoneProperty(ZigBeeEndpoint endpoint)
        {
            if (iasZones.TryGetValue(endpoint.Node, out var zones))
                PublishZoneProperty(endpoint, zones, GetZoneProperty(endpoint), null);
        }

        private string GetZoneProperty(ZigBeeEndpoint endpoint)
        {
            string address = endpoint.GetIeeeAddress().ToString();
            ZigBeeNodeData data;
            lock (modules) data = modules.Find(m => m.Address == address)?.CustomData as ZigBeeNodeData;
            var type = CachedZoneType(endpoint.GetInputCluster(ZclIasZoneCluster.CLUSTER_ID)?.GetAttribute(ZclIasZoneCluster.ATTR_ZONETYPE));
            return ZigBeeIasZones.Property(type, data, endpoint.EndpointId);
        }

        private void PublishZoneProperty(ZigBeeEndpoint endpoint, ZigBeeIasZones zones, string path, int? alarm)
        {
            string address = endpoint.GetIeeeAddress().ToString();
            zones.Update(endpoint.EndpointId, path, alarm,
                (key, level) => OnInterfacePropertyChanged(this.GetDomain(), address, "ZigBee Node", key, level));
        }

        internal void ReportZoneStatus(ZigBeeEndpoint endpoint, ushort value) =>
            ReportZoneStatus(endpoint.GetIeeeAddress().ToString(), endpoint, value);

        private void ReportZoneStatus(string address, ZigBeeEndpoint endpoint, ushort value)
        {
            void Publish(string propertyName, int reading) => OnInterfacePropertyChanged(this.GetDomain(), address, "ZigBee Node", propertyName, reading);
            var status = (IasZoneStatusBitmap)value;
            Publish("ZigBeeNode.ZoneStatus", value);
            int alarm = (status & (IasZoneStatusBitmap.ALARM_1 | IasZoneStatusBitmap.ALARM_2)) != 0 ? 1 : 0;
            string path = endpoint == null ? ModuleEvents.Sensor_Alarm : GetZoneProperty(endpoint);
            if (path != ModuleEvents.Sensor_MotionDetect && path != ModuleEvents.Sensor_Flood)
                Publish(ModuleEvents.Status_Level, alarm);
            if (endpoint == null) Publish(ModuleEvents.Sensor_Alarm, alarm);
            else
            {
                PublishZoneProperty(endpoint, iasZones.GetValue(endpoint.Node, _ => new ZigBeeIasZones()), path, alarm);
                _ = ReadMissingZoneType(endpoint);
            }
            Publish(ModuleEvents.Sensor_Tamper, (status & IasZoneStatusBitmap.TAMPER) != 0 ? 1 : 0);
            Publish("ZigBeeNode.BatteryLow", (status & IasZoneStatusBitmap.BATTERY) != 0 ? 1 : 0);
        }
    }

    internal sealed class ConBeeNetworkManager : ZigBeeNetworkManager, IZigBeeTransportReceive
    {
        internal ConBeeNetworkManager(ZigbeeDongleConBee transport, Action<ZigBeeEndpoint, ushort> reportZoneStatus = null)
            : base(new ZigBeeIasTransport(transport, reportZoneStatus)) { }

        void IZigBeeTransportReceive.ReceiveCommand(ZigBeeApsFrame frame)
        {
            // ConBee 1.5.0 places the group ID in DestinationAddress and can deliver
            // group commands with endpoint 0. ZigBeeNet accepts endpoint 1 or 0xFF for ZCL.
            if (frame.Profile == 0x0104 && frame.DestinationEndpoint == 0 &&
                frame.DestinationAddress != 0 && frame.DestinationAddress != LocalNwkAddress && frame.DestinationAddress < 0xFFF8 &&
                frame.Payload != null && frame.Payload.Length >= 3 && (frame.Payload[0] & 0x0F) == 0x01 &&
                (frame.Cluster == ZclOnOffCluster.CLUSTER_ID || frame.Cluster == ZclLevelControlCluster.CLUSTER_ID ||
                 (frame.Cluster == ZclScenesCluster.CLUSTER_ID && frame.Payload[2] == RecallSceneCommand.COMMAND_ID &&
                  frame.Payload.Length >= 6)))
            {
                frame.DestinationEndpoint = 0xFF;
            }
            base.ReceiveCommand(frame);
        }
    }

    [Serializable]
    public class ZigBeeNodeData
    {
        private double _level;
        private bool explicitlyOff;
        public double Level {
            get => _level;
            set
            {
                _level = value;
                if (_level != 0)
                {
                    LastLevel = _level;
                }
            }
        }
        public double LastLevel;
        public void SetOnOff(bool on)
        {
            explicitlyOff = !on;
            Level = on ? (LastLevel > 0 ? LastLevel : 1) : 0;
        }
        internal void SetLevelWithOnOff(double brightness)
        {
            explicitlyOff = brightness == 0;
            Level = brightness;
        }
        internal bool ApplyReportedLevel(double brightness)
        {
            // Some dimmers report their next power-on brightness while the output is off.
            if (explicitlyOff)
            {
                if (brightness > 0) LastLevel = brightness;
                return false;
            }
            Level = brightness;
            return true;
        }
        public ushort Transition = 4; // 400ms
        public ModuleTypes Type = ModuleTypes.Generic;
        public ModuleTypes? DetectedType;
        public bool TypeDetectedAutomatically;
        public string ManufacturerName = "";
        public string ModelIdentifier = "";
    }
    
    public class ZigBeeCommandListener : IZigBeeCommandListener
    {
        private readonly ZigBee _zigBee;

        public ZigBeeCommandListener(ZigBee zigBeeInterface)
        {
            _zigBee = zigBeeInterface;
        }
        public void CommandReceived(ZigBeeCommand command)
        {
            MigService.Log.Debug(command);
            if (_zigBee == null || command.SourceAddress == null) return;
            var node = _zigBee.GetNode(command.SourceAddress.Address);
            if (node == null) return;
            if (command is DeviceAnnounce)
                _zigBee.ControllerEvent("Controller.Status", "Announce node " + node.IeeeAddress);
            else
                _zigBee.ReceiveReport(node.IeeeAddress.ToString(), command, node);
        }
    }

    public class ZigBeeNetworkNodeListener : IZigBeeNetworkNodeListener
    {
        private readonly ZigBee _zigBee;
        public ZigBeeNetworkNodeListener(ZigBee zigBeeInterface)
        {
            _zigBee = zigBeeInterface;
        }
        public void NodeAdded(ZigBeeNode node)
        {
            if (node.NetworkAddress != 0)
            {
                _zigBee.AddNode(node);
            }
        }

        public void NodeRemoved(ZigBeeNode node)
        {
            _zigBee.RemoveNode(node);
        }

        public void NodeUpdated(ZigBeeNode node)
        {
            _zigBee.UpdateNode(node);
        }
    }
}
