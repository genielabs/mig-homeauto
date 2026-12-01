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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using MIG.Config;
using MIG.Interfaces.HomeAutomation.Commons;

using ZWaveLib;
using ZWaveLib.CommandClasses;
using ZWaveLib.Values;
using Version = ZWaveLib.CommandClasses.Version;

namespace MIG.Interfaces.HomeAutomation
{

    public class ZWave : MigInterface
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

            Basic_Get,
            Basic_Set,

            SwitchBinary_Get,
            SwitchBinary_Set,

            SwitchMultilevel_Get,
            SwitchMultilevel_Set,

            MultiInstance_Get,
            MultiInstance_Set,
            MultiInstance_GetCount,

            Battery_Get,

            Association_Get,
            Association_Set,
            Association_Remove,

            ManufacturerSpecific_Get,
            NodeInfo_Get,

            Config_ParameterGet,
            Config_ParameterSet,

            WakeUp_Get,
            WakeUp_Set,
            WakeUp_SendToSleep,
            WakeUp_GetAlwaysAwake,
            WakeUp_SetAlwaysAwake,

            SensorBinary_Get,
            SensorMultiLevel_Get,

            Meter_Get,
            Meter_SupportedGet,
            Meter_Reset,

            Control_On,
            Control_Off,
            Control_Level,
            Control_Toggle,

            Thermostat_ModeGet,
            Thermostat_ModeSet,
            Thermostat_SetPointGet,
            Thermostat_SetPointSet,
            Thermostat_FanModeGet,
            Thermostat_FanModeSet,
            Thermostat_FanStateGet,
            Thermostat_OperatingStateGet,

            UserCode_Set,

            Version_Report,
            Version_Get,
            Version_GetAll,

            DoorLock_Set,
            DoorLock_Get,

            Db_Update,
            Db_GetDevice,
            Notification_SupportedGet,
            Notification_EventSupportedGet,
            Powerlevel_Get,
            ZWavePlusInfo_Get,
            AssociationGroup_GetName,
            AssociationGroup_GetInfo,
            AssociationGroup_GetCommandList,
            MultiChannelAssociation_GetGroupCount,
            MultiChannelAssociation_Get,
            Control_ColorHsb
        }

        // Z-Wave specific events
        const string EventPath_Basic
           = "ZWaveNode.Basic";
        const string EventPath_SwitchBinary
            = "ZWaveNode.SwitchBinary";
        const string EventPath_SwitchMultilevel
            = "ZWaveNode.SwitchMultilevel";
        const string EventPath_WakeUpInterval
            = "ZWaveNode.WakeUpInterval";
        const string EventPath_Battery
            = "ZWaveNode.Battery";
        const string EventPath_MultiInstance
            = "ZWaveNode.MultiInstance";
        const string EventPath_Associations
            = "ZWaveNode.Associations";
        const string EventPath_ConfigVariables
            = "ZWaveNode.Variables";
        const string EventPath_NodeInfo
            = "ZWaveNode.NodeInfo";
        const string EventPath_RoutingInfo
            = "ZWaveNode.RoutingInfo";
        const string EventPath_ManufacturerSpecific
            = "ZWaveNode.ManufacturerSpecific";
        const string EventPath_VersionReport
            = "ZWaveNode.VersionReport";
        const string PlusInfoReport = "ZWaveNode.ZWavePlusInfo.Report";
        const string GroupNameReport = "ZWaveNode.AssociationGroup.Name";
        const string GroupInfoReport = "ZWaveNode.AssociationGroup.Info";
        const string GroupCommandsReport = "ZWaveNode.AssociationGroup.CommandList";
        const string MultiChannelCount = "ZWaveNode.MultiChannelAssociation.GroupCount";
        const string MultiChannelGroup = "ZWaveNode.MultiChannelAssociation.Group";

        #endregion

        #region Private fields

        private const int NumberOfAddAttempts = 60;
        private const int NumberOfRemoveAttempts = 60;
        private const int DelayBetweenAttempts = 500;
        
        private ZWaveController controller;
        private readonly ConcurrentDictionary<string, Lazy<ResponseText>> pendingNodeReads =
            new ConcurrentDictionary<string, Lazy<ResponseText>>();
        private readonly ConditionalWeakTable<ZWaveNode, ConcurrentDictionary<int, ZWaveColor>> colorStates =
            new ConditionalWeakTable<ZWaveNode, ConcurrentDictionary<int, ZWaveColor>>();

        private byte lastRemovedNode;
        private byte lastAddedNode;

        private bool updateDbRunning;

        #endregion

        #region MIG Interface members

        public event InterfaceModulesChangedEventHandler InterfaceModulesChanged;
        public event InterfacePropertyChangedEventHandler InterfacePropertyChanged;

        public bool IsEnabled { get; set; }

        public List<Option> Options { get; set; }

        public void OnSetOption(Option option)
        {
            if (IsEnabled)
                Connect();
        }

        public List<InterfaceModule> GetModules()
        {
            List<InterfaceModule> modules = new List<InterfaceModule>();
            if (controller != null)
            {
                for (int d = 0; d < controller.Nodes.Count; d++)
                {
                    var node = controller.Nodes[d];
                    // add new module
                    InterfaceModule module = new InterfaceModule();
                    module.Domain = this.GetDomain();
                    module.Address = node.Id.ToString();
                    //module.Description = "ZWave Node";
                    module.CustomData = new ZWaveNodeData()
                    {
                        Type = ModuleTypes.Generic
                    };
                    if (node.ProtocolInfo.GenericType != (byte)GenericType.None)
                    {
                        switch (node.ProtocolInfo.GenericType)
                        {
                        case (byte)GenericType.StaticController:
                            module.Description = "Static Controller";
                            module.CustomData.Type = ModuleTypes.Generic;
                            break;

                        case (byte)GenericType.SwitchBinary:
                            module.Description = "Binary Switch";
                            module.CustomData.Type = ModuleTypes.Switch;
                            break;

                        case (byte)GenericType.SwitchMultilevel:
                            module.Description = "Multilevel Switch";
                            module.CustomData.Type = ModuleTypes.Dimmer;
                            break;

                        case (byte)GenericType.Thermostat:
                            module.Description = "Thermostat";
                            module.CustomData.Type = ModuleTypes.Thermostat;
                            break;
                            
                        case (byte)GenericType.SensorAlarm:
                            module.Description = "Alarm Sensor";
                            module.CustomData.Type = ModuleTypes.Sensor;
                            break;

                        case (byte)GenericType.SensorBinary:
                            module.Description = "Binary Sensor";
                            module.CustomData.Type = ModuleTypes.Sensor;
                            break;

                        case (byte)GenericType.SensorMultilevel:
                            module.Description = "Multilevel Sensor";
                            module.CustomData.Type = ModuleTypes.Sensor;
                            break;

                        case (byte)GenericType.Meter:
                            module.Description = "ZWave Meter";
                            module.CustomData.Type = ModuleTypes.Sensor;
                            break;

                        case (byte)GenericType.EntryControl:
                            module.Description = "ZWave Door Lock";
                            module.CustomData.Type = ModuleTypes.DoorLock;
                            break;

                        }
                    }
                    if (IsColorTunableSwitch(node) && ColorState(node, 0).HasRgb)
                    {
                        module.Description = "Color Switch";
                        module.CustomData.Type = ModuleTypes.Color;
                    }
                    modules.Add(module);
                }
            }
            return modules;
        }

        public bool IsConnected
        {
            get
            {
                return (controller.Status == ControllerStatus.Ready);
            }
        }

        public object InterfaceControl(MigInterfaceCommand request)
        {
            ResponseText returnValue = new ResponseText("OK");
            bool raiseEvent = false;
            string eventParameter = ModuleEvents.Status_Level;
            string eventValue = "";

            string nodeId = request.Address;
            Commands command;
            Enum.TryParse(request.Command.Replace(".", "_"), out command);
            bool numericAddress = byte.TryParse(nodeId, out byte nodeNumber);
            ZWaveNode node = nodeNumber > 0 ? controller.GetNode(nodeNumber) : null;
            switch (command)
            {
                case Commands.Control_ColorHsb:
                    return ControlColor(node, request.GetOption(0));
                case Commands.ZWavePlusInfo_Get:
                    return ReadNodeReport(node, PlusInfoReport, () => ZWavePlusInfo.Get(node));
                case Commands.MultiChannelAssociation_GetGroupCount:
                    return ReadNodeReport(node, MultiChannelCount, () => MultiChannelAssociation.GetGroupCount(node));
                case Commands.AssociationGroup_GetName:
                    return ReadGroupReport(node, request, GroupNameReport, AssociationGroupInformation.GetName);
                case Commands.AssociationGroup_GetInfo:
                    return ReadGroupReport(node, request, GroupInfoReport, AssociationGroupInformation.GetInfo);
                case Commands.AssociationGroup_GetCommandList:
                    return ReadGroupReport(node, request, GroupCommandsReport, AssociationGroupInformation.GetCommandList);
                case Commands.MultiChannelAssociation_Get:
                    return ReadGroupReport(node, request, MultiChannelGroup, MultiChannelAssociation.Get);
            }
            if (numericAddress)
            {
                switch (command)
                {

                case Commands.Controller_Discovery:
                    controller.Discovery();
                    break;

                case Commands.Controller_SoftReset:
                    controller.SoftReset();
                    break;

                case Commands.Controller_HardReset:
                    controller.HardReset();
                    controller.Discovery();
                    break;

                case Commands.Controller_HealNetwork:
                    controller.HealNetwork();
                    break;

                case Commands.Controller_NodeNeighborUpdate:
                    controller.RequestNeighborsUpdateOptions(nodeNumber);
                    controller.RequestNeighborsUpdate(nodeNumber);
                    controller.GetNeighborsRoutingInfo(nodeNumber);
                    returnValue = GetResponseValue(nodeNumber, EventPath_RoutingInfo);
                    break;

                case Commands.Controller_NodeRoutingInfo:
                    controller.GetNeighborsRoutingInfo(nodeNumber);
                    returnValue = GetResponseValue(nodeNumber, EventPath_RoutingInfo);
                    break;

                case Commands.Controller_NodeAdd:
                    lastAddedNode = 0;
                    controller.BeginNodeAdd();
                    for (int i = 0; i < NumberOfAddAttempts; i++)
                    {
                        if (lastAddedNode > 0)
                        {
                            break;
                        }
                        Thread.Sleep(DelayBetweenAttempts);
                    }
                    controller.StopNodeAdd();
                    returnValue = new ResponseText(lastAddedNode.ToString());
                    break;

                case Commands.Controller_NodeRemove:
                    lastRemovedNode = 0;
                    controller.BeginNodeRemove();
                    for (int i = 0; i < NumberOfRemoveAttempts; i++)
                    {
                        if (lastRemovedNode > 0)
                        {
                            break;
                        }
                        Thread.Sleep(DelayBetweenAttempts);
                    }
                    controller.StopNodeRemove();
                    returnValue = new ResponseText(lastRemovedNode.ToString());
                    break;

                case Commands.Basic_Set:
                    {
                        raiseEvent = true;
                        var level = int.Parse(request.GetOption(0));
                        eventValue = level.ToString(CultureInfo.InvariantCulture);
                        Basic.Set(node, (byte)level);
                    }
                    break;

                case Commands.Basic_Get:
                    Basic.Get(node);
                    returnValue = GetResponseValue(nodeNumber, EventPath_Basic);
                    break;

                case Commands.SwitchBinary_Set:
                    {
                        raiseEvent = true;
                        var level = int.Parse(request.GetOption(0));
                        eventValue = level.ToString(CultureInfo.InvariantCulture);
                        SwitchBinary.Set(node, (byte)level);
                    }
                    break;

                case Commands.SwitchBinary_Get:
                    SwitchBinary.Get(node);
                    returnValue = GetResponseValue(nodeNumber, EventPath_SwitchBinary);
                    break;

                case Commands.SwitchMultilevel_Set:
                    {
                        raiseEvent = true;
                        var level = int.Parse(request.GetOption(0));
                        eventValue = level.ToString(CultureInfo.InvariantCulture);
                        SwitchMultilevel.Set(node, (byte)level);
                    }
                    break;

                case Commands.Powerlevel_Get:
                    if (node == null) return new ResponseText("ERR_NODE_NOT_FOUND");
                    returnValue = GetResponseValue(nodeNumber, "ZWaveNode.Powerlevel.Report", () => Powerlevel.Get(node));
                    break;

                case Commands.SwitchMultilevel_Get:
                    SwitchMultilevel.Get(node);
                    returnValue = GetResponseValue(nodeNumber, EventPath_SwitchMultilevel);
                    break;

                case Commands.MultiInstance_GetCount:
                    {
                        string commandType = request.GetOption(0).Replace(".", "");
                        switch (commandType)
                        {
                        case "SwitchBinary":
                            MultiInstance.GetCount(node, (byte)CommandClass.SwitchBinary);
                            break;
                        case "SwitchMultiLevel":
                            MultiInstance.GetCount(node, (byte)CommandClass.SwitchMultilevel);
                            break;
                        case "SensorBinary":
                            MultiInstance.GetCount(node, (byte)CommandClass.SensorBinary);
                            break;
                        case "SensorMultiLevel":
                            MultiInstance.GetCount(node, (byte)CommandClass.SensorMultilevel);
                            break;
                        }
                        returnValue = GetResponseValue(nodeNumber, EventPath_MultiInstance + "." + commandType + ".Count");
                    }
                    break;

                case Commands.MultiInstance_Get:
                    {
                        byte instance = (byte)int.Parse(request.GetOption(1));
                        string commandType = request.GetOption(0).Replace(".", "");
                        switch (commandType)
                        {
                        case "SwitchBinary":
                            MultiInstance.SwitchBinaryGet(node, instance);
                            break;
                        case "SwitchMultiLevel":
                            MultiInstance.SwitchMultiLevelGet(node, instance);
                            break;
                        case "SensorBinary":
                            MultiInstance.SensorBinaryGet(node, instance);
                            break;
                        case "SensorMultiLevel":
                            MultiInstance.SensorMultiLevelGet(node, instance);
                            break;
                        }
                        returnValue = GetResponseValue(nodeNumber, EventPath_MultiInstance + "." + commandType + "." + instance);
                    }
                    break;

                case Commands.MultiInstance_Set:
                    {
                        byte instance = (byte)int.Parse(request.GetOption(1));
                        int value = int.Parse(request.GetOption(2));
                        //
                        //raisepropchanged = true;
                        //parampath += "." + instance; // Status.Level.<instance>
                        //
                        switch (request.GetOption(0))
                        {
                        case "Switch.Binary":
                            MultiInstance.SwitchBinarySet(node, instance, value);
                        //raiseparam = (double.Parse(request.GetOption(2)) / 255).ToString();
                            break;
                        case "Switch.MultiLevel":
                            MultiInstance.SwitchMultiLevelSet(node, instance, value);
                        //raiseparam = (double.Parse(request.GetOption(2)) / 100).ToString(); // TODO: should it be 99 ?
                            break;
                        }
                    }
                    break;

                case Commands.SensorBinary_Get:
                    SensorBinary.Get(node);
                    break;

                case Commands.SensorMultiLevel_Get:
                    SensorMultilevel.Get(node);
                    break;

                case Commands.Meter_Get:
                // see ZWaveLib Sensor.cs for EnergyMeterScale options
                    int scaleType = 0;
                    int.TryParse(request.GetOption(0), out scaleType);
                    Meter.Get(node, (byte)(scaleType << 0x03));
                    break;

                case Commands.Meter_SupportedGet:
                    Meter.GetSupported(node);
                    break;

                case Commands.Notification_SupportedGet:
                    if (node == null)
                        return new ResponseText("ERROR");
                    Alarm.GetSupported(node);
                    break;

                case Commands.Notification_EventSupportedGet:
                    if (node == null || !byte.TryParse(request.GetOption(0), out byte notificationType) || notificationType == 0)
                        return new ResponseText("ERROR");
                    Alarm.GetSupportedEvents(node, notificationType);
                    break;

                case Commands.Meter_Reset:
                    Meter.Reset(node);
                    break;

                case Commands.NodeInfo_Get:
                    controller.GetNodeInformationFrame(nodeNumber);
                    returnValue = GetResponseValue(nodeNumber, EventPath_NodeInfo);
                    break;

                case Commands.Version_Report:
                    Version.Report(node);
                    returnValue = GetResponseValue(nodeNumber, EventPath_VersionReport);
                    break;

                case Commands.Battery_Get:
                    Battery.Get(node);
                    returnValue = GetResponseValue(nodeNumber, EventPath_Battery);
                    break;

                case Commands.Association_Set:
                    Association.Set(node, (byte)int.Parse(request.GetOption(0)), (byte)int.Parse(request.GetOption(1)));
                    break;

                case Commands.Association_Get:
                    byte group = (byte)int.Parse(request.GetOption(0));
                    Association.Get(node, group);
                    returnValue = GetResponseValue(nodeNumber, EventPath_Associations + "." + group);
                    break;

                case Commands.Association_Remove:
                    Association.Remove(node, (byte)int.Parse(request.GetOption(0)), (byte)int.Parse(request.GetOption(1)));
                    break;

                case Commands.ManufacturerSpecific_Get:
                    ManufacturerSpecific.Get(node);
                    returnValue = GetResponseValue(nodeNumber, EventPath_ManufacturerSpecific);
                    break;

                case Commands.Config_ParameterSet:
                    Configuration.Set(node, (byte)int.Parse(request.GetOption(0)), int.Parse(request.GetOption(1)));
                    break;

                case Commands.Config_ParameterGet:
                    byte position = (byte)int.Parse(request.GetOption(0));
                    Configuration.Get(node, position);
                    returnValue = GetResponseValue(nodeNumber, EventPath_ConfigVariables + "." + position);
                    break;

                case Commands.WakeUp_Get:
                    WakeUp.Get(node);
                    returnValue = GetResponseValue(nodeNumber, EventPath_WakeUpInterval);
                    break;

                case Commands.WakeUp_Set:
                    WakeUp.Set(node, uint.Parse(request.GetOption(0)));
                    break;

                case Commands.WakeUp_SendToSleep:
                    WakeUp.SendToSleep(node);
                    break;

                case Commands.WakeUp_GetAlwaysAwake:
                    returnValue = new ResponseText(WakeUp.GetAlwaysAwake(node) ? "1" : "0");
                    break;

                case Commands.WakeUp_SetAlwaysAwake:
                    WakeUp.SetAlwaysAwake(node, uint.Parse(request.GetOption(0)) == 1 ? true : false);
                    break;

                case Commands.Version_Get:
                    returnValue = new ResponseText("ERROR");
                    CommandClass cclass;
                    Enum.TryParse(request.GetOption(0), out cclass);
                    if (cclass != CommandClass.NotSet)
                    {
                        var nodeCclass = node.GetCommandClass(cclass);
                        if (nodeCclass != null && nodeCclass.Version != 0)
                        {
                            returnValue = new ResponseText(nodeCclass.Version.ToString());
                        }
                        else
                        {
                            Version.Get(node, cclass); 
                            returnValue = GetResponseValue(nodeNumber, "ZWaveNode.Version." + cclass);
                        }
                    }
                    break;

                case Commands.Version_GetAll:
                    controller.GetNodeCcsVersion(node);
                    break;

                case Commands.Control_On:
                    raiseEvent = true;
                    double lastLevel = GetNormalizedValue(GetNodeLastLevel(node));
                    eventValue = lastLevel > 0 ? lastLevel.ToString(CultureInfo.InvariantCulture) : "1";
                    if (node.SupportCommandClass(CommandClass.SwitchMultilevel))
                        SwitchMultilevel.Set(node, 0xFF);
                    else if (node.SupportCommandClass(CommandClass.SwitchBinary))
                        SwitchBinary.Set(node, 0xFF);
                    else
                        Basic.Set(node, 0xFF);
                    SetNodeLevel(node, 0xFF);
                    break;

                case Commands.Control_Off:
                    raiseEvent = true;
                    eventValue = "0";
                    if (node.SupportCommandClass(CommandClass.SwitchMultilevel))
                        SwitchMultilevel.Set(node, 0x00);
                    else if (node.SupportCommandClass(CommandClass.SwitchBinary))
                        SwitchBinary.Set(node, 0x00);
                    else
                        Basic.Set(node, 0x00);
                    SetNodeLevel(node, 0x00);
                    break;

                case Commands.Control_Level:
                    {
                        raiseEvent = true;
                        var level = int.Parse(request.GetOption(0));
                        eventValue = Math.Round(level / 100D, 2).ToString(CultureInfo.InvariantCulture);
                        // the max value should be obtained from node parameters specifications,
                        // here we assume that the commonly used interval is [0-99] for most multilevel switches
                        if (level >= 100)
                            level = 99;
                        if (node.SupportCommandClass(CommandClass.SwitchMultilevel))
                            SwitchMultilevel.Set(node, (byte)level);
                        else
                            Basic.Set(node, (byte)level);
                        SetNodeLevel(node, (byte)level);
                    }
                    break;

                case Commands.Control_Toggle:
                    raiseEvent = true;
                    if (GetNodeLevel(node) == 0)
                    {
                        double lastOnLevel = GetNormalizedValue(GetNodeLastLevel(node));
                        eventValue = lastOnLevel > 0 ? lastOnLevel.ToString(CultureInfo.InvariantCulture) : "1";
                        if (node.SupportCommandClass(CommandClass.SwitchMultilevel))
                            SwitchMultilevel.Set(node, 0xFF);
                        else if (node.SupportCommandClass(CommandClass.SwitchBinary))
                            SwitchBinary.Set(node, 0xFF);
                        else
                            Basic.Set(node, 0xFF);
                        SetNodeLevel(node, 0xFF);
                    }
                    else
                    {
                        eventValue = "0";
                        if (node.SupportCommandClass(CommandClass.SwitchMultilevel))
                            SwitchMultilevel.Set(node, 0x00);
                        else if (node.SupportCommandClass(CommandClass.SwitchBinary))
                            SwitchBinary.Set(node, 0x00);
                        else
                            Basic.Set(node, 0x00);
                        SetNodeLevel(node, 0x00);
                    }
                    break;

                case Commands.Thermostat_ModeGet:
                    ThermostatMode.Get(node);
                    break;

                case Commands.Thermostat_ModeSet:
                    {
                        ThermostatMode.Value mode = (ThermostatMode.Value)Enum.Parse(typeof(ThermostatMode.Value), request.GetOption(0));
                        //
                        raiseEvent = true;
                        eventParameter = "Thermostat.Mode";
                        eventValue = request.GetOption(0);
                        //
                        ThermostatMode.Set(node, mode);
                    }
                    break;

                case Commands.Thermostat_SetPointGet:
                    {
                        ThermostatSetPoint.Value mode = (ThermostatSetPoint.Value)Enum.Parse(typeof(ThermostatSetPoint.Value), request.GetOption(0));
                        ThermostatSetPoint.Get(node, mode);
                    }
                    break;

                case Commands.Thermostat_SetPointSet:
                    {
                        ThermostatSetPoint.Value mode = (ThermostatSetPoint.Value)Enum.Parse(typeof(ThermostatSetPoint.Value), request.GetOption(0));
                        double temperature = double.Parse(request.GetOption(1).Replace(',', '.'), CultureInfo.InvariantCulture);
                        //
                        raiseEvent = true;
                        eventParameter = "Thermostat.SetPoint." + request.GetOption(0);
                        eventValue = temperature.ToString(CultureInfo.InvariantCulture);
                        //
                        ThermostatSetPoint.Set(node, mode, temperature);
                    }
                    break;

                case Commands.Thermostat_FanModeGet:
                    ThermostatFanMode.Get(node);
                    break;

                case Commands.Thermostat_FanModeSet:
                    {
                        ThermostatFanMode.Value mode = (ThermostatFanMode.Value)Enum.Parse(typeof(ThermostatFanMode.Value), request.GetOption(0));
                        //
                        raiseEvent = true;
                        eventParameter = "Thermostat.FanMode";
                        eventValue = request.GetOption(0);
                        //
                        ThermostatFanMode.Set(node, mode);
                    }
                    break;

                case Commands.Thermostat_FanStateGet:
                    ThermostatFanState.Get(node);
                    break;

                case Commands.Thermostat_OperatingStateGet:
                    ThermostatOperatingState.GetOperatingState(node);
                    break;

                case Commands.UserCode_Set:
                    byte userId = byte.Parse(request.GetOption(0));
                    byte userIdStatus = byte.Parse(request.GetOption(1));
                    byte[] tagCode = ZWaveLib.Utility.HexStringToByteArray(request.GetOption(2));
                    UserCode.Set(node, new UserCodeValue(userId, userIdStatus, tagCode));
                    break;

                case Commands.DoorLock_Get:
                    DoorLock.Get(node);
                    returnValue = GetResponseValue(nodeNumber, ModuleEvents.Status_DoorLock);
                    break;

                case Commands.DoorLock_Set:
                    {
                        DoorLock.Value mode = (DoorLock.Value)Enum.Parse(typeof(DoorLock.Value), request.GetOption(0));
                        DoorLock.Set(node, mode);
                    }
                    break;

                case Commands.Db_Update:
                    {
                        var p1db = new Pepper1Db();
                        p1db.Update(request.GetOption(0));
                        break;
                    }
                case Commands.Db_GetDevice:
                    {
                        var p1db = new Pepper1Db();
                        returnValue = new ResponseText(p1db.GetDeviceInfo(request.GetOption(0), request.GetOption(1)));
                        break;
                    }
                }
            }

            if (raiseEvent)
            {
                //ZWaveNode node = _controller.GetDevice ((byte)int.Parse (nodeid));
                OnInterfacePropertyChanged(this.GetDomain(), nodeId, "ZWave Node", eventParameter, eventValue);
                if (node != null && eventParameter == ModuleEvents.Status_Level &&
                    double.TryParse(eventValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double brightness))
                    ObserveColorLevel(node, 0, brightness);
            }
            //
            return returnValue;
        }

        public bool Connect()
        {
            InitializeDb();
            int commandDelay = 100;
            if (this.GetOption("Delay") != null)
                int.TryParse(this.GetOption("Delay").Value, out commandDelay);
            controller.CommandDelay = commandDelay;
            controller.PortName = this.GetOption("Port").Value;
            controller.Connect();
            return true;
        }

        public void Disconnect()
        {
            controller.Disconnect();
        }

        public bool IsDevicePresent()
        {
            /*
            List<USBDeviceInfo> devices = new List<USBDeviceInfo>();

            ManagementObjectCollection collection;
            using (var searcher = new ManagementObjectSearcher(@"Select * From Win32_USBHub"))
            collection = searcher.Get();      

            foreach (var device in collection)
            {
            devices.Add(new USBDeviceInfo(
                (string)device.GetPropertyValue("DeviceID"),
                (string)device.GetPropertyValue("PNPDeviceID"),
                (string)device.GetPropertyValue("Description")
            ));
            }

            collection.Dispose();
            */
            //bool present = false;
            ////
            //Console.WriteLine(LibUsbDevice.LegacyLibUsbDeviceList.Count);
            //foreach (UsbRegistry usbdev in LibUsbDevice.AllDevices)
            //{
            //    if ((usbdev.Vid == 0x10C4 && usbdev.Pid == 0xEA60) || usbdev.FullName.ToUpper().Contains("CP2102"))
            //    {
            //        present = true;
            //        break;
            //    }
            //}
            //return present;
            return true;
        }

        #endregion

        #region Public members

        public ZWave() : this(new ZWaveController())
        {
        }

        internal ZWave(ZWaveController controller)
        {
            this.controller = controller;
            controller.ControllerStatusChanged += Controller_ControllerStatusChanged;
            controller.DiscoveryProgress += Controller_DiscoveryProgress;
            controller.HealProgress += Controller_HealProgress;
            controller.NodeOperationProgress += Controller_NodeOperationProgress;
            controller.NodeUpdated += Controller_NodeUpdated;
        }


        #endregion

        #region Private members

        /*
        class USBDeviceInfo
        {
            public USBDeviceInfo(string deviceID, string pnpDeviceID, string description)
            {
                this.DeviceID = deviceID;
                this.PnpDeviceID = pnpDeviceID;
                this.Description = description;
            }
            public string DeviceID { get; private set; }
            public string PnpDeviceID { get; private set; }
            public string Description { get; private set; }
        }
        */

        private void InitializeDb()
        {
            // Upon start we should check existence of pepper1 database and create it if needed.
            var p1Db = new Pepper1Db();
            if (!p1Db.DbExists && !updateDbRunning)
            {
                updateDbRunning = true;
                ThreadPool.QueueUserWorkItem(o => {
                    try { p1Db.Update(); } catch { }
                    updateDbRunning = false;
                });
            }
        }

        private void Controller_ControllerStatusChanged(object sender, ControllerStatusEventArgs args)
        {
            var controller = (sender as ZWaveController);
            switch (args.Status)
            {
            case ControllerStatus.Connected:
                // Initialize the controller and get the node list
                controller.Initialize();
                break;
            case ControllerStatus.Disconnected:
                break;
            case ControllerStatus.Initializing:
                break;
            case ControllerStatus.Ready:
                // Query all nodes (Basic Classes, Node Information Frame, Manufacturer Specific[, Command Class version])
                // Enabled by default
                if (this.GetOption("StartupDiscovery") == null || this.GetOption("StartupDiscovery").Value != "0")
                    controller.Discovery();
                break;
            case ControllerStatus.Error:
                controller.Connect();
                break;
            }
        }

        private void Controller_NodeOperationProgress(object sender, NodeOperationProgressEventArgs args)
        {
            // this will fire on a node operation such as Add, Remove, Updating Routing, etc..
            switch (args.Status)
            {
            case NodeQueryStatus.NodeAdded:
                lastAddedNode = args.NodeId;
                OnInterfacePropertyChanged(this.GetDomain(), "1", "Z-Wave Controller", "Controller.Status", "Added node " + args.NodeId);
                OnInterfaceModulesChanged(this.GetDomain());
                break;
            case NodeQueryStatus.NodeUpdated:
                OnInterfacePropertyChanged(this.GetDomain(), "1", "Z-Wave Controller", "Controller.Status", "Updated node " + args.NodeId);
                //OnInterfaceModulesChanged(this.Domain);
                break;
            case NodeQueryStatus.NodeRemoved:
                lastRemovedNode = args.NodeId;
                OnInterfacePropertyChanged(this.GetDomain(), "1", "Z-Wave Controller", "Controller.Status", "Removed node " + args.NodeId);
                OnInterfaceModulesChanged(this.GetDomain());
                break;
            case NodeQueryStatus.Timeout:
                OnInterfacePropertyChanged(this.GetDomain(), "1", "Z-Wave Controller", "Controller.Status", "Node " + args.NodeId + " response timeout!");
                break;
            case NodeQueryStatus.Error:
                OnInterfacePropertyChanged(this.GetDomain(), args.NodeId.ToString(), "Z-Wave Node", "Status.Error", "Response timeout!");
                break;
            default:
                OnInterfacePropertyChanged(this.GetDomain(), "1", "Z-Wave Controller", "Controller.Status", String.Format("Node {0} Status {1}", args.NodeId, args.Status));
                break;
            }
        }

        private void Controller_DiscoveryProgress(object sender, DiscoveryProgressEventArgs args)
        {
            //var controller = (sender as ZWaveController);
            switch (args.Status)
            {
            case DiscoveryStatus.DiscoveryStart:
                OnInterfacePropertyChanged(this.GetDomain(), "1", "Z-Wave Controller", "Controller.Status", "Discovery Started");
                break;
            case DiscoveryStatus.DiscoveryEnd:
                OnInterfacePropertyChanged(this.GetDomain(), "1", "Z-Wave Controller", "Controller.Status", "Discovery Complete");
                OnInterfaceModulesChanged(this.GetDomain());
                break;
            }
        }

        private void Controller_HealProgress(object sender, HealProgressEventArgs args)
        {
            switch (args.Status)
            {
            case HealStatus.HealStart:
                OnInterfacePropertyChanged(this.GetDomain(), "1", "Z-Wave Controller", "Controller.Status", "Network Heal Started");
                break;
            case HealStatus.HealEnd:
                OnInterfacePropertyChanged(this.GetDomain(), "1", "Z-Wave Controller", "Controller.Status", "Network Heal Complete");
                break;
            }
        }

        private static string GetMeterProperty(EnergyValue reading)
        {
            string path;
            switch (reading.Parameter)
            {
                case ZWaveEnergyScaleType.kWh: path = ModuleEvents.Meter_KwHour; break;
                case ZWaveEnergyScaleType.kVAh: path = ModuleEvents.Meter_KvaHour; break;
                case ZWaveEnergyScaleType.Watt: path = ModuleEvents.Meter_Watts; break;
                case ZWaveEnergyScaleType.Pulses: path = ModuleEvents.Meter_Pulses; break;
                case ZWaveEnergyScaleType.ACVolt: path = ModuleEvents.Meter_AcVoltage; break;
                case ZWaveEnergyScaleType.ACCurrent: path = ModuleEvents.Meter_AcCurrent; break;
                case ZWaveEnergyScaleType.PowerFactor: path = ModuleEvents.Meter_PowerFactor; break;
                case ZWaveEnergyScaleType.ReactivePower: path = ModuleEvents.Meter_ReactivePower; break;
                case ZWaveEnergyScaleType.ReactiveEnergy: path = ModuleEvents.Meter_ReactiveEnergy; break;
                default: path = null; break;
            }
            if (path != null)
            {
                switch (reading.RateType)
                {
                    case MeterRateType.Unspecified:
                    case MeterRateType.Import: return path;
                    case MeterRateType.Export: return path.Insert("Meter.".Length, "Export.");
                }
            }
            // Keep the protocol identifiers for readings without a corresponding MIG quantity.
            return FormattableString.Invariant($"ZWaveNode.Meter.Type.{reading.MeterType}.Scale.{reading.Scale}.Rate.{(int)reading.RateType}");
        }

        private void Controller_NodeUpdated(object sender, NodeUpdatedEventArgs args)
        {
            for (var eventData = args.Event; eventData != null; eventData = eventData.NestedEvent)
            {
                if (eventData is MeterReadingEvent meter)
                {
                    string path = GetIndexedParameterPath(GetMeterProperty(meter.Reading), meter.Instance);
                    OnInterfacePropertyChanged(this.GetDomain(), meter.Node.Id.ToString(), "ZWave Node", path, meter.Reading.Value);
                    continue;
                }
                string eventPath = "UnknwonParameter";
                object eventValue = eventData.Value;
                switch (eventData.Parameter)
                {
                    case EventParameter.MeterPower:
                        eventPath = GetIndexedParameterPath(ModuleEvents.Sensor_Power, eventData.Instance);
                        break;
                    case EventParameter.Battery:
                        OnInterfacePropertyChanged(this.GetDomain(), eventData.Node.Id.ToString(), "ZWave Node", EventPath_Battery, eventValue);
                        eventPath = ModuleEvents.Status_Battery;
                        break;
                    case EventParameter.NodeInfo:
                        eventPath = EventPath_NodeInfo;
                        if (Supports(eventData.Node, CommandClass.ColorSwitch))
                            ColorSwitch.GetSupportedComponents(eventData.Node);
                        break;
                    case EventParameter.ColorSwitchSupportedReport:
                        HandleColorCapabilities(eventData.Node, eventData.Instance, (ColorSwitchSupportedReport)eventValue);
                        continue;
                    case EventParameter.ColorSwitchReport:
                        var colorNode = eventData.Node;
                        int endpoint = eventData.Instance;
                        ColorState(colorNode, endpoint).ObserveColor((ColorSwitchReport)eventValue,
                            value => PublishColor(colorNode, endpoint, value));
                        continue;
                    case EventParameter.RoutingInfo:
                        eventPath = EventPath_RoutingInfo;
                        break;
                    case EventParameter.SensorGeneric:
                        eventPath = ModuleEvents.Sensor_Generic;
                        break;
                    case EventParameter.SensorTemperature:
                        eventPath = ModuleEvents.Sensor_Temperature;
                        break;
                    case EventParameter.SensorHumidity:
                        eventPath = ModuleEvents.Sensor_Humidity;
                        break;
                    case EventParameter.SensorLuminance:
                        eventPath = ModuleEvents.Sensor_Luminance;
                        break;
                    case EventParameter.SensorMotion:
                        eventPath = ModuleEvents.Sensor_MotionDetect;
                        break;
                    case EventParameter.WaterFlow:
                        eventPath = ModuleEvents.Sensor_WaterFlow;
                        break;
                    case EventParameter.WaterPressure:
                        eventPath = ModuleEvents.Sensor_WaterPressure;
                        break;
                    case EventParameter.Ultraviolet:
                        eventPath = ModuleEvents.Sensor_Ultraviolet;
                        break;
                    case EventParameter.AlarmGeneric:
                        eventPath = ModuleEvents.Sensor_Alarm;
                        // Translate generic alarm into specific Door Lock event values if node is an entry control type device
                        //at this level the sender is the controller so get the node from eventData
                        if (eventData.Node.ProtocolInfo.GenericType == (byte) GenericType.EntryControl)
                        {
                            eventPath = ModuleEvents.Status_DoorLock;
                            //! do not convert to string since Alarms accept ONLY numbers a string would be outputed as NaN
                            //! for now let it as is.
                            //eventValue = ((DoorLock.Alarm)(byte)value).ToString();
                        }
                        break;
                    case EventParameter.AlarmDoorWindow:
                        eventPath = ModuleEvents.Sensor_DoorWindow;
                        break;
                    case EventParameter.AlarmTampered:
                        eventPath = ModuleEvents.Sensor_Tamper;
                        break;
                    case EventParameter.AlarmSmoke:
                        eventPath = ModuleEvents.Sensor_Smoke;
                        break;
                    case EventParameter.AlarmCarbonMonoxide:
                        eventPath = ModuleEvents.Sensor_CarbonMonoxide;
                        break;
                    case EventParameter.AlarmCarbonDioxide:
                        eventPath = ModuleEvents.Sensor_CarbonDioxide;
                        break;
                    case EventParameter.AlarmHeat:
                        eventPath = ModuleEvents.Sensor_Heat;
                        break;
                    case EventParameter.AlarmFlood:
                        eventPath = ModuleEvents.Sensor_Flood;
                        break;
                    case EventParameter.DoorLockStatus:
                        eventPath = ModuleEvents.Status_DoorLock;
                        eventValue = ((DoorLock.Value) (byte) eventValue).ToString();
                        break;
                    case EventParameter.ManufacturerSpecific:
                        ManufacturerSpecificInfo mf = (ManufacturerSpecificInfo) eventValue;
                        eventPath = EventPath_ManufacturerSpecific;
                        eventValue = mf.ManufacturerId + ":" + mf.TypeId + ":" + mf.ProductId;
                        break;
                    case EventParameter.Configuration:
                        eventPath = EventPath_ConfigVariables + "." + eventData.Instance;
                        break;
                    case EventParameter.Association:
                        var associationResponse = (Association.AssociationResponse) eventValue;
                        OnInterfacePropertyChanged(this.GetDomain(), eventData.Node.Id.ToString(), "ZWave Node", EventPath_Associations + ".Max", associationResponse.Max);
                        OnInterfacePropertyChanged(this.GetDomain(), eventData.Node.Id.ToString(), "ZWave Node", EventPath_Associations + ".Count", associationResponse.Count);
                        eventPath = EventPath_Associations + "." + associationResponse.GroupId; // TODO: implement generic group/node association instead of fixed one
                        eventValue = associationResponse.NodeList;
                        break;
                    case EventParameter.MultiinstanceSwitchBinaryCount:
                        eventPath = EventPath_MultiInstance + ".SwitchBinary.Count";
                        break;
                    case EventParameter.MultiinstanceSwitchMultilevelCount:
                        eventPath = EventPath_MultiInstance + ".SwitchMultiLevel.Count";
                        break;
                    case EventParameter.MultiinstanceSensorBinaryCount:
                        eventPath = EventPath_MultiInstance + ".SensorBinary.Count";
                        break;
                    case EventParameter.MultiinstanceSensorMultilevelCount:
                        eventPath = EventPath_MultiInstance + ".SensorMultiLevel.Count";
                        break;
                    case EventParameter.MultiinstanceSwitchBinary:
                        eventPath = EventPath_MultiInstance + ".SwitchBinary." + eventData.Instance;
                        break;
                    case EventParameter.MultiinstanceSwitchMultilevel:
                        eventPath = EventPath_MultiInstance + ".SwitchMultiLevel." + eventData.Instance;
                        break;
                    case EventParameter.MultiinstanceSensorBinary:
                        eventPath = EventPath_MultiInstance + ".SensorBinary." + eventData.Instance;
                        break;
                    case EventParameter.MultiinstanceSensorMultilevel:
                        eventPath = EventPath_MultiInstance + ".SensorMultiLevel." + eventData.Instance;
                        break;
                    case EventParameter.WakeUpInterval:
                        eventPath = EventPath_WakeUpInterval;
                        break;
                    case EventParameter.WakeUpSleepingStatus:
                        eventPath = "ZWaveNode.WakeUpSleepingStatus";
                        break;
                    case EventParameter.WakeUpNotify:
                        eventPath = "ZWaveNode.WakeUpNotify";
                        break;
                    case EventParameter.Basic:
                        eventPath = EventPath_Basic;
                        PublishLevelReport(eventData.Node, eventData.Instance, (double)eventValue);
                        break;
                    case EventParameter.SwitchBinary:
                        eventPath = EventPath_SwitchBinary;
                        PublishLevelReport(eventData.Node, eventData.Instance, (double)eventValue);
                        break;
                    case EventParameter.SwitchMultilevel:
                        eventPath = EventPath_SwitchMultilevel;
                        PublishLevelReport(eventData.Node, eventData.Instance, (double)eventValue);
                        break;
                    case EventParameter.ThermostatMode:
                        eventPath = "Thermostat.Mode";
                        eventValue = ((ThermostatMode.Value) eventValue).ToString();
                        break;
                    case EventParameter.ThermostatOperatingState:
                        eventPath = "Thermostat.OperatingState";
                        eventValue = ((ThermostatOperatingState.Value) eventValue).ToString();
                        break;
                    case EventParameter.ThermostatFanMode:
                        eventPath = "Thermostat.FanMode";
                        eventValue = ((ThermostatFanMode.Value) eventValue).ToString();
                        break;
                    case EventParameter.ThermostatFanState:
                        eventPath = "Thermostat.FanState";
                        eventValue = ((ThermostatFanState.Value) eventValue).ToString();
                        break;
                    case EventParameter.ThermostatHeating:
                        eventPath = "Thermostat.Heating";
                        break;
                    case EventParameter.ThermostatSetBack:
                        eventPath = "Thermostat.SetBack";
                        break;
                    case EventParameter.ThermostatSetPoint:
                        // value stores a dynamic object with Type and Value fields: value = { Type = ..., Value = ... }
                        eventPath = "Thermostat.SetPoint." + ((ThermostatSetPoint.Value) ((dynamic) eventValue).Type);
                        eventValue = ((dynamic) eventValue).Value;
                        break;
                    case EventParameter.UserCode:
                        eventPath = "EntryControl.UserCode";
                        eventValue = ((UserCodeValue) eventValue).TagCodeToHexString();
                        break;
                    case EventParameter.SecurityNodeInformationFrame:
                        eventPath = "ZWaveNode.SecuredNodeInfo";
                        break;
                    case EventParameter.VersionCommandClass:
                        if (eventValue is NodeVersion)
                        {
                            eventPath = "ZWaveNode.VersionReport";
                            eventValue = (eventValue as NodeVersion).ToString();
                        }
                        else
                        {
                            eventPath = "ZWaveNode.Version." + (eventValue as VersionValue).CmdClass;
                            eventValue = (eventValue as VersionValue).Version;
                        }
                        break;

                    case EventParameter.Hail:
                        eventPath = "ZWaveNode.Hail";
                        break;
                    case EventParameter.DeviceResetLocally:
                        eventPath = "ZWaveNode.DeviceResetLocally";
                        break;
                    case EventParameter.PowerlevelReport:
                        eventPath = "ZWaveNode.Powerlevel.Report";
                        eventValue = Newtonsoft.Json.JsonConvert.SerializeObject(eventValue);
                        break;
                    case EventParameter.ZWavePlusInfoReport:
                        eventPath = GetIndexedParameterPath(PlusInfoReport, eventData.Instance);
                        eventValue = Newtonsoft.Json.JsonConvert.SerializeObject(eventValue);
                        break;
                    case EventParameter.AssociationGroupNameReport:
                        var name = (AssociationGroupNameReport)eventValue;
                        eventPath = GetIndexedParameterPath(GroupNameReport + "." + name.GroupId, eventData.Instance);
                        eventValue = name.Name;
                        break;
                    case EventParameter.AssociationGroupInfoReport:
                        var info = (AssociationGroupInfoReport)eventValue;
                        foreach (var group in info.Groups)
                        {
                            string path = GetIndexedParameterPath(GroupInfoReport + "." + group.GroupId, eventData.Instance);
                            string json = Newtonsoft.Json.JsonConvert.SerializeObject(new {
                                group.GroupId, group.Mode, group.Profile, group.EventCode, info.DynamicInfo
                            });
                            OnInterfacePropertyChanged(this.GetDomain(), eventData.Node.Id.ToString(), "ZWave Node", path, json);
                        }
                        continue;
                    case EventParameter.AssociationGroupCommandListReport:
                        var commandList = (AssociationGroupCommandListReport)eventValue;
                        eventPath = GetIndexedParameterPath(GroupCommandsReport + "." + commandList.GroupId, eventData.Instance);
                        eventValue = Newtonsoft.Json.JsonConvert.SerializeObject(commandList);
                        break;
                    case EventParameter.MultiChannelAssociationGroupCount:
                        eventPath = GetIndexedParameterPath(MultiChannelCount, eventData.Instance);
                        break;
                    case EventParameter.MultiChannelAssociationReport:
                        var associations = (MultiChannelAssociationReport)eventValue;
                        eventPath = GetIndexedParameterPath(MultiChannelGroup + "." + associations.GroupId, eventData.Instance);
                        eventValue = Newtonsoft.Json.JsonConvert.SerializeObject(new {
                            associations.GroupId, associations.MaxNodes,
                            Nodes = associations.Nodes.Select(id => (int)id), associations.Endpoints
                        });
                        break;
                    case EventParameter.CentralSceneNotification:
                        eventPath = "ZWaveNode.CentralScene.Notification";
                        if (eventValue is CentralSceneValue)
                            eventValue = (eventValue as CentralSceneValue).ToString();
                        break;

                    case EventParameter.MeterSupportedReport:
                        eventPath = GetIndexedParameterPath("ZWaveNode.Meter.SupportedReport", eventData.Instance);
                        eventValue = Newtonsoft.Json.JsonConvert.SerializeObject(eventValue);
                        break;
                    case EventParameter.NotificationSupportedReport:
                        eventPath = GetIndexedParameterPath("ZWaveNode.Notification.SupportedReport", eventData.Instance);
                        eventValue = Newtonsoft.Json.JsonConvert.SerializeObject(eventValue);
                        break;
                    case EventParameter.NotificationEventSupportedReport:
                        var supported = (NotificationEventSupportedReport)eventValue;
                        eventPath = GetIndexedParameterPath("ZWaveNode.Notification.SupportedEvents." + supported.Type, eventData.Instance);
                        eventValue = Newtonsoft.Json.JsonConvert.SerializeObject(supported.Events);
                        break;

                    case EventParameter.CentralSceneSupportedReport:
                        eventPath = "ZWaveNode.CentralScene.SupportedReport";
                        break;

                    default:
                        MigService.Log.Warn("Unhandled event from node {0} (Event={1}, Id={2}, Value={3})", eventData.Node.Id, eventData.Parameter, eventData.Instance, eventValue);
                        break;
                }

                OnInterfacePropertyChanged(this.GetDomain(), eventData.Node.Id.ToString(), "ZWave Node", eventPath, eventValue);
            }
        }

        private ZWaveColor ColorState(ZWaveNode node, int endpoint) =>
            colorStates.GetOrCreateValue(node).GetOrAdd(endpoint, _ => new ZWaveColor());

        private static bool IsColorTunableSwitch(ZWaveNode node)
        {
            // 0x02 identifies Color Tunable in both switch generic device classes.
            return node.ProtocolInfo.SpecificType == 0x02 &&
                (node.ProtocolInfo.GenericType == (byte)GenericType.SwitchMultilevel ||
                 node.ProtocolInfo.GenericType == (byte)GenericType.SwitchBinary);
        }

        private static bool Supports(ZWaveNode node, CommandClass commandClass)
        {
            bool ContainsSupported(byte[] frame, int offset)
            {
                for (int i = offset; frame != null && i < frame.Length; i++)
                {
                    if (frame[i] == 0xef) break; // Command classes after the mark are controlled.
                    if (frame[i] == (byte)commandClass) return true;
                    if (frame[i] >= 0xf1) i++; // Skip the rest of the extended command class ID.
                }
                return false;
            }
            return ContainsSupported(node.NodeInformationFrame, 3) ||
                ContainsSupported(node.SecuredNodeInformationFrame, 0);
        }

        private void HandleColorCapabilities(ZWaveNode node, int endpoint, ColorSwitchSupportedReport report)
        {
            var state = ColorState(node, endpoint);
            bool previousRgb = state.HasRgb;
            state.SetSupported(report);
            if (endpoint == 0 && IsColorTunableSwitch(node) && previousRgb != state.HasRgb)
                OnInterfaceModulesChanged(this.GetDomain());
            if (!state.HasRgb) return;
            if (endpoint == 0 && !state.Level.HasValue) ReadLightLevel(node);
            foreach (var channel in ZWaveColor.RgbComponents)
                ColorSwitch.Get(node, channel, (byte)endpoint);
        }

        private void PublishLevelReport(ZWaveNode node, int endpoint, double raw)
        {
            double level = GetNormalizedValue(raw);
            if (endpoint == 0) SetNodeLevel(node, Convert.ToByte(raw));
            OnInterfacePropertyChanged(this.GetDomain(), node.Id.ToString(), "ZWave Node",
                GetIndexedParameterPath(ModuleEvents.Status_Level, endpoint), level.ToString(CultureInfo.InvariantCulture));
            ObserveColorLevel(node, endpoint, level);
        }

        private void ObserveColorLevel(ZWaveNode node, int endpoint, double level) =>
            ColorState(node, endpoint).ObserveLevel(level, value => PublishColor(node, endpoint, value));

        private void PublishColor(ZWaveNode node, int endpoint, string hsb) =>
            OnInterfacePropertyChanged(this.GetDomain(), node.Id.ToString(), "ZWave Node",
                GetIndexedParameterPath(ModuleEvents.Status_ColorHsb, endpoint), hsb);

        private ResponseStatus ControlColor(ZWaveNode node, string options)
        {
            if (node == null) return new ResponseStatus(Status.Error, "Unknown Z-Wave node.");
            if (!ZWaveColor.TryParse(options, out double hue, out double saturation, out double brightness, out byte duration))
                return new ResponseStatus(Status.Error, "Expected H,S,B (0–1) with an optional transition in seconds (0–7620).");
            var state = ColorState(node, 0);
            var channels = state.MakeColor(hue, saturation);
            if (channels == null)
            {
                if (state.HasCapabilities || !Supports(node, CommandClass.ColorSwitch))
                    return new ResponseStatus(Status.Error, "The node does not support RGB color control.");
                ColorSwitch.GetSupportedComponents(node);
                return new ResponseStatus(Status.Error, "The node's color capabilities are being read. Try again shortly.");
            }

            int revision = state.BeginControl();
            int version = node.GetCommandClass(CommandClass.ColorSwitch)?.Version ?? 0;
            bool multilevel = Supports(node, CommandClass.SwitchMultilevel);
            bool binary = !multilevel && Supports(node, CommandClass.SwitchBinary);
            int level = binary ? (brightness > 0 ? 0xff : 0)
                : Math.Min(99, (int)Math.Round(brightness * 100, MidpointRounding.AwayFromZero));
            bool changeLevel = state.Level != GetNormalizedValue(level);

            ColorSwitch.Set(node, channels, version >= 2 ? duration : (byte?)null);
            if (changeLevel)
            {
                if (multilevel) SwitchMultilevel.Set(node, level);
                else if (binary) SwitchBinary.Set(node, level);
                else Basic.Set(node, (byte)level);
            }
            int delay = version < 2 ? 1 : duration <= 0x7f ? duration : (duration - 0x7f) * 60;
            _ = ReadColorAfterTransition();
            return new ResponseStatus(Status.Ok);

            async Task ReadColorAfterTransition()
            {
                try
                {
                    if (delay != 0) await Task.Delay(TimeSpan.FromSeconds(delay)).ConfigureAwait(false);
                    if (!state.IsCurrent(revision) || controller.GetNode(node.Id) != node) return;
                    if (changeLevel) ReadLightLevel(node);
                    foreach (var channel in ZWaveColor.RgbComponents) ColorSwitch.Get(node, channel);
                }
                catch (Exception e) { MigService.Log.Debug($"Could not refresh Z-Wave light {node.Id}: {e.Message}"); }
            }
        }

        private static void ReadLightLevel(ZWaveNode node)
        {
            if (Supports(node, CommandClass.SwitchMultilevel)) SwitchMultilevel.Get(node);
            else if (Supports(node, CommandClass.SwitchBinary)) SwitchBinary.Get(node);
            else Basic.Get(node);
        }

        private ResponseText ReadGroupReport(ZWaveNode node, MigInterfaceCommand request, string path,
            Func<ZWaveNode, byte, ZWaveMessage> send)
        {
            if (!byte.TryParse(request.GetOption(0), NumberStyles.None, CultureInfo.InvariantCulture, out byte group) || group == 0)
                return new ResponseText("ERR_INVALID_GROUP");
            return ReadNodeReport(node, path + "." + group, () => send(node, group));
        }

        private ResponseText ReadNodeReport(ZWaveNode node, string path, Action send)
        {
            if (node == null) return new ResponseText("ERR_NODE_NOT_FOUND");
            // Sending a second Get can restart a fragmented association report.
            string key = node.Id + "/" + path;
            return pendingNodeReads.GetOrAdd(key, k => new Lazy<ResponseText>(() =>
            {
                try { return GetResponseValue(node.Id, path, send); }
                finally { pendingNodeReads.TryRemove(k, out _); }
            })).Value;
        }

        private ResponseText GetResponseValue(byte nodeNumber, string eventPath, Action request = null)
        {
            var reply = new TaskCompletionSource<string>();
            InterfacePropertyChangedEventHandler eventHandler = (sender, property) =>
            {
                if (property.EventData.Source == nodeNumber.ToString() && property.EventData.Property == eventPath)
                {
                    reply.TrySetResult(property.EventData.Value.ToString());
                }
            };
            InterfacePropertyChanged += eventHandler;
            try
            {
                request?.Invoke();
                return new ResponseText(reply.Task.Wait(ZWaveMessage.SendMessageTimeoutMs)
                    ? reply.Task.Result : "ERR_TIMEOUT");
            }
            finally
            {
                InterfacePropertyChanged -= eventHandler;
            }
        }

        private string GetIndexedParameterPath(string basePath, int parameterId)
        {
            if (parameterId > 0)
            {
                basePath += "." + parameterId;
            }
            return basePath;
        }

        private void SetNodeLevel(ZWaveNode node, int level)
        {
            node.UpdateData("Level", level);
            if (level > 0)
                node.UpdateData("LastLevel", level);
        }

        private int GetNodeLevel(ZWaveNode node)
        {
            return (int)node.GetData("Level", 0).Value;
        }

        private int GetNodeLastLevel(ZWaveNode node)
        {
            return (int)node.GetData("LastLevel", 0).Value;
        }

        private double GetNormalizedValue(double val)
        {
            double normalizedval = (Math.Round(val / 100D, 2));
            if (normalizedval >= 0.99)
                normalizedval = 1.0;
            return normalizedval;
        }

        protected virtual void OnInterfaceModulesChanged(string domain)
        {
            if (InterfaceModulesChanged != null)
            {
                var args = new InterfaceModulesChangedEventArgs(domain);
                InterfaceModulesChanged(this, args);
            }
        }

        protected virtual void OnInterfacePropertyChanged(string domain, string source, string description, string propertyPath, object propertyValue)
        {
            var subscribers = InterfacePropertyChanged;
            if (subscribers != null)
            {
                var args = new InterfacePropertyChangedEventArgs(domain, source, description, propertyPath, propertyValue);
                new Thread(() =>
                {
                    subscribers(this, args);
                }).Start();
            }
        }

        #endregion

    }

    public class ZWaveNodeData
    {
        private double level = 0;
        public double Level {
            get => level;
            set
            {
                level = value;
                if (level != 0)
                {
                    LastLevel = level;
                }
            }
        }
        public double LastLevel;
        public ModuleTypes Type = ModuleTypes.Generic;
    }
}
