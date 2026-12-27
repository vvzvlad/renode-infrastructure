//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.GPIOPort
{
    // An output has the level of its latch. An input has the level driven from outside; until something drives it,
    // the level of its pull resistor. Software and the interrupts see the level only while the input of the pin is enabled.
    // The registers go on over a reset, only input 32, the reset by power-on or by the pin, clears them.
    // Debouncing and the wake-up from deep sleep are only stored.
    public class RT584_GPIO : BaseGPIOPort, IDoubleWordPeripheral, IProvidesRegisterCollection<DoubleWordRegisterCollection>, IKnownSize
    {
        public RT584_GPIO(IMachine machine, RT584_SystemControl systemControl) : base(machine, PinsCount)
        {
            this.systemControl = systemControl;
            IRQ = new GPIO();
            RegistersCollection = new DoubleWordRegisterCollection(this);
            DefineRegisters();
            systemControl.PullsChanged += UpdateState;
            UpdateState();
        }

        public override void Reset()
        {
            // The pull resistors and what the lines lead to are reset together with this block, some of it later
            this.GetMachine().LocalTimeSource.ExecuteInNearestSyncedState(_ =>
            {
                UpdateState();
                DriveLines();
            });
        }

        public uint ReadDoubleWord(long offset)
        {
            return RegistersCollection.Read(offset);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            RegistersCollection.Write(offset, value);
        }

        public override void OnGPIO(int number, bool value)
        {
            if(number == ColdResetInput)
            {
                if(value)
                {
                    ColdReset();
                }
                return;
            }
            if(!CheckPinNumber(number))
            {
                return;
            }
            base.OnGPIO(number, value);
            drivenPins |= 1u << number;
            UpdateState();
        }

        public long Size => 0x1000;

        public DoubleWordRegisterCollection RegistersCollection { get; }

        public GPIO IRQ { get; }

        private void DefineRegisters()
        {
            Registers.StateOrSetOutputHigh.Define(this)
                .WithValueField(0, 32, name: "STATE / OUTPUT_HIGH",
                    valueProviderCallback: _ => levels,
                    writeCallback: (_, value) => outputLatch |= (uint)value)
                .WithWriteCallback((_, __) => UpdateState());

            Registers.InterruptStatusOrSetOutputLow.Define(this)
                .WithValueField(0, 32, name: "INT_STATUS / OUTPUT_LOW",
                    valueProviderCallback: _ => interruptStatus,
                    writeCallback: (_, value) => outputLatch &= ~(uint)value)
                .WithWriteCallback((_, __) => UpdateState());

            Registers.SetOutputEnable.Define(this)
                .WithValueField(0, 32, out outputEnable, FieldMode.Read | FieldMode.Set, name: "OUTPUT_EN")
                .WithWriteCallback((_, __) => UpdateState());

            Registers.OutputStateOrClearOutputEnable.Define(this)
                .WithValueField(0, 32, name: "OUTPUT_STATE / INPUT_EN",
                    valueProviderCallback: _ => outputLatch,
                    writeCallback: (_, value) => outputEnable.Value &= ~value)
                .WithWriteCallback((_, __) => UpdateState());

            interruptEnable = DefineSetAndClearRegisters(Registers.SetInterruptEnable, Registers.ClearInterruptEnable, "INT_ENABLE");

            Registers.SetEdgeTriggered.Define(this, 0xFFFFFFFF)
                .WithValueField(0, 32, out edgeTriggered, FieldMode.Read | FieldMode.Set, name: "EDGE_TRIG")
                .WithWriteCallback((_, __) => UpdateState());

            Registers.SetLevelTriggered.Define(this)
                .WithValueField(0, 32, name: "LEVEL_TRIG",
                    valueProviderCallback: _ => (uint)~edgeTriggered.Value,
                    writeCallback: (_, value) => edgeTriggered.Value &= ~value)
                .WithWriteCallback((_, __) => UpdateState());

            activeHigh = DefineSetAndClearRegisters(Registers.SetActiveHigh, Registers.ClearActiveHigh, "POSITIVE");
            bothEdges = DefineSetAndClearRegisters(Registers.SetBothEdges, Registers.ClearBothEdges, "BOTH_EDGE_EN");

            Registers.ClearInterrupt.Define(this)
                .WithValueField(0, 32, FieldMode.Write, name: "EDGE_INT_CLR",
                    writeCallback: (_, value) => interruptStatus &= ~(uint)value)
                .WithWriteCallback((_, __) => UpdateState());

            Registers.Loopback.Define(this)
                .WithTag("LOOPBACK", 0, 32);

            inputEnable = DefineSetAndClearRegisters(Registers.SetInputEnable, Registers.ClearInputEnable, "ENABLE_INPUT");
            DefineSetAndClearRegisters(Registers.SetDebounceEnable, Registers.ClearDebounceEnable, "DEBOUNCE_EN");

            Registers.DebounceTime.Define(this)
                .WithValueField(0, 32, name: "DEBOUNCE_TIME");

            DefineSetAndClearRegisters(Registers.SetWakeUpEnable, Registers.ClearWakeUpEnable, "DS_EN");
            DefineSetAndClearRegisters(Registers.SetWakeUpPolarity, Registers.ClearWakeUpPolarity, "DS_INV");
        }

        private IValueRegisterField DefineSetAndClearRegisters(Registers setRegister, Registers clearRegister, string name)
        {
            setRegister.Define(this)
                .WithValueField(0, 32, out var bits, FieldMode.Read | FieldMode.Set, name: name)
                .WithWriteCallback((_, __) => UpdateState());

            clearRegister.Define(this)
                .WithValueField(0, 32, FieldMode.Write, name: $"{name}_CLR",
                    writeCallback: (_, value) => bits.Value &= ~value)
                .WithWriteCallback((_, __) => UpdateState());

            return bits;
        }

        // What drives the pins from outside isn't changed
        private void ColdReset()
        {
            RegistersCollection.Reset();
            outputLatch = 0;
            interruptStatus = 0;
            levels = 0;
            UpdateState();
        }

        private void UpdateState()
        {
            var pinLevels = GetPinLevels();
            var previousLevels = levels;
            levels = pinLevels & (uint)inputEnable.Value;
            var rising = levels & ~previousLevels & (uint)(activeHigh.Value | bothEdges.Value);
            var falling = ~levels & previousLevels & (uint)(~activeHigh.Value | bothEdges.Value);
            var active = ~(levels ^ (uint)activeHigh.Value);
            // A level is latched too. The status doesn't depend on the interrupt enable.
            interruptStatus |= ((rising | falling) & (uint)edgeTriggered.Value) | (active & (uint)~edgeTriggered.Value);

            SetConnectionsStateUsingBits(pinLevels);
            IRQ.Set((interruptStatus & interruptEnable.Value) != 0);
        }

        private void DriveLines()
        {
            foreach(var line in Connections.Values.Append(IRQ))
            {
                foreach(var endpoint in line.Endpoints)
                {
                    endpoint.Receiver.OnGPIO(endpoint.Number, line.IsSet);
                }
            }
        }

        private uint GetPinLevels()
        {
            var inputs = (BitHelper.GetValueFromBitsArray(State) & drivenPins) | (systemControl.PulledUpPins & ~drivenPins);
            var outputs = (uint)outputEnable.Value;
            return (outputLatch & outputs) | (inputs & ~outputs);
        }

        private uint outputLatch;
        private uint interruptStatus;
        // The levels of the pins with the input enabled
        private uint levels;
        private uint drivenPins;

        private IValueRegisterField outputEnable;
        private IValueRegisterField inputEnable;
        private IValueRegisterField interruptEnable;
        private IValueRegisterField edgeTriggered;
        private IValueRegisterField activeHigh;
        private IValueRegisterField bothEdges;

        private readonly RT584_SystemControl systemControl;

        private const int PinsCount = 32;
        private const int ColdResetInput = PinsCount;

        private enum Registers
        {
            StateOrSetOutputHigh = 0x00,
            InterruptStatusOrSetOutputLow = 0x04,
            SetOutputEnable = 0x08,
            OutputStateOrClearOutputEnable = 0x0C,
            SetInterruptEnable = 0x10,
            ClearInterruptEnable = 0x14,
            SetEdgeTriggered = 0x18,
            SetLevelTriggered = 0x1C,
            SetActiveHigh = 0x20,
            ClearActiveHigh = 0x24,
            SetBothEdges = 0x28,
            ClearBothEdges = 0x2C,
            ClearInterrupt = 0x30,
            Loopback = 0x34,
            SetInputEnable = 0x38,
            ClearInputEnable = 0x3C,
            SetDebounceEnable = 0x40,
            ClearDebounceEnable = 0x44,
            DebounceTime = 0x48,
            SetWakeUpEnable = 0x50,
            ClearWakeUpEnable = 0x54,
            SetWakeUpPolarity = 0x58,
            ClearWakeUpPolarity = 0x5C,
        }
    }
}
