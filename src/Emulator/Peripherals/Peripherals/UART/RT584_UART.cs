//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.UART
{
    public class RT584_UART : UARTBase, IDoubleWordPeripheral, IProvidesRegisterCollection<DoubleWordRegisterCollection>, IKnownSize
    {
        // A core that reads the same value of LineStatus twice in a row, with no other access to the UART in between, waits for the line.
        // To save the host from executing its loop, every such read makes the core skip `pollingSkipMicroseconds` of virtual time, unless it is 0.
        public RT584_UART(IMachine machine, ulong frequency = 32000000, ulong pollingSkipMicroseconds = 0) : base(machine)
        {
            this.frequency = frequency;
            pollingSkip = TimeInterval.FromMicroseconds(pollingSkipMicroseconds);
            IRQ = new GPIO();
            RegistersCollection = new DoubleWordRegisterCollection(this);
            DefineRegisters();

            transmitTimer = new LimitTimer(machine.ClockSource, frequency, this, "transmitter", workMode: WorkMode.OneShot, eventEnabled: true);
            transmitTimer.LimitReached += FinishTransmission;
            receiveTimer = new LimitTimer(machine.ClockSource, frequency, this, "receiver", workMode: WorkMode.OneShot, eventEnabled: true);
            receiveTimer.LimitReached += ReceiveNextCharacter;
            Reset();
        }

        public override void Reset()
        {
            base.Reset();
            RegistersCollection.Reset();
            transmitTimer.Reset();
            receiveTimer.Reset();
            transmitFifo.Clear();
            incomingCharacters.Clear();
            shiftRegister = null;
            polledLineStatus = null;
            dmaBytesLeft = 0;
            transmitFifoEmptyPending = false;
            lineErrorPending = false;
            dmaTransmitPending = false;
            UpdateInterrupts();
        }

        // Terminals deliver a whole message at once. Its first character is received immediately,
        // the following ones at the pace of the line.
        public override void WriteChar(byte value)
        {
            if(!enabled.Value)
            {
                this.Log(LogLevel.Debug, "UART disabled; dropping the received character: 0x{0:X}", value);
                return;
            }

            incomingCharacters.Enqueue(value);
            if(!receiveTimer.Enabled)
            {
                ReceiveNextCharacter();
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            var value = RegistersCollection.Read(offset);
            if(offset != (long)Registers.LineStatus)
            {
                polledLineStatus = null;
                return value;
            }

            if(polledLineStatus == value)
            {
                SkipPolling();
            }
            polledLineStatus = value;
            return value;
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            polledLineStatus = null;
            RegistersCollection.Write(offset, value);
        }

        public long Size => 0x1000;

        public GPIO IRQ { get; }

        public override uint BaudRate => (uint)(frequency / CyclesPerBit);

        public override Bits StopBits => twoStopBits.Value ? Bits.Two : Bits.One;

        public override Parity ParityBit
        {
            get
            {
                if(!parityEnabled.Value)
                {
                    return Parity.None;
                }
                return evenParity.Value ? Parity.Even : Parity.Odd;
            }
        }

        public DoubleWordRegisterCollection RegistersCollection { get; }

        protected override void CharWritten()
        {
            UpdateInterrupts();
        }

        protected override void QueueEmptied()
        {
            UpdateInterrupts();
        }

        private void DefineRegisters()
        {
            Registers.Data.Define(this)
                .WithValueField(0, 8, name: "RBR_THR",
                    valueProviderCallback: _ =>
                    {
                        TryGetCharacter(out var character);
                        return character;
                    },
                    writeCallback: (_, value) => WriteTransmitFifo((byte)value))
                .WithReservedBits(8, 24);

            Registers.InterruptEnable.Define(this)
                .WithFlag(0, out receivedDataInterruptEnabled, name: "RDI")
                .WithFlag(1, out transmitFifoEmptyInterruptEnabled, name: "THRI")
                .WithFlag(2, out lineErrorInterruptEnabled, name: "RLSI")
                .WithTaggedFlag("MSI", 3)
                .WithTaggedFlag("RX_TIMEOUT", 4)
                .WithTaggedFlag("DMA_RX_INTR", 5)
                .WithFlag(6, out dmaTransmitInterruptEnabled, name: "DMA_TX_INTR")
                .WithReservedBits(7, 25)
                .WithChangeCallback((_, __) => UpdateInterrupts());

            // Any character in the receive FIFO raises the interrupt, whatever TRIGGER is
            Registers.FifoControl.Define(this)
                .WithReservedBits(0, 1)
                .WithFlag(1, FieldMode.Write, name: "CLEAR_RCVR",
                    writeCallback: (_, value) =>
                    {
                        if(value)
                        {
                            ClearBuffer();
                        }
                    })
                .WithFlag(2, FieldMode.Write, name: "CLEAR_XMIT",
                    writeCallback: (_, value) =>
                    {
                        if(value)
                        {
                            transmitFifo.Clear();
                            dmaBytesLeft = 0;
                        }
                    })
                .WithFlag(3, FieldMode.Write, name: "DMA_SELECT")
                .WithReservedBits(4, 2)
                .WithTag("TRIGGER", 6, 2)
                .WithTag("RTS_LEVEL", 8, 2)
                .WithReservedBits(10, 22);

            Registers.LineControl.Define(this)
                .WithValueField(0, 2, out wordLength, name: "WLEN")
                .WithFlag(2, out twoStopBits, name: "STOP")
                .WithFlag(3, out parityEnabled, name: "PARITY")
                .WithFlag(4, out evenParity, name: "EPAR")
                .WithTaggedFlag("SPAR", 5)
                .WithTaggedFlag("SBC", 6)
                .WithReservedBits(7, 25);

            Registers.ModemControl.Define(this)
                .WithReservedBits(0, 1)
                .WithTaggedFlag("RTS", 1)
                .WithReservedBits(2, 2)
                .WithTaggedFlag("LOOP", 4)
                .WithTaggedFlag("HW_AUTOFLOW_EN", 5)
                .WithReservedBits(6, 26);

            // Parity errors, framing errors and breaks never occur
            Registers.LineStatus.Define(this)
                .WithFlag(0, FieldMode.Read, name: "DR", valueProviderCallback: _ => Count > 0)
                .WithFlag(1, out overrunError, FieldMode.Read | FieldMode.WriteOneToClear, name: "OE")
                .WithFlag(2, FieldMode.Read | FieldMode.WriteOneToClear, name: "PE")
                .WithFlag(3, FieldMode.Read | FieldMode.WriteOneToClear, name: "FE")
                .WithFlag(4, FieldMode.Read | FieldMode.WriteOneToClear, name: "BI")
                .WithFlag(5, FieldMode.Read, name: "THRE", valueProviderCallback: _ => transmitFifo.Count == 0)
                .WithFlag(6, FieldMode.Read, name: "TEMT", valueProviderCallback: _ => transmitFifo.Count == 0 && !shiftRegister.HasValue)
                .WithReservedBits(7, 25);

            Registers.ModemStatus.Define(this)
                .WithTaggedFlag("DCTS", 0)
                .WithReservedBits(1, 3)
                .WithTaggedFlag("CTS", 4)
                .WithReservedBits(5, 27);

            Registers.InterruptStatus.Define(this)
                .WithFlag(0, FieldMode.Read, name: "RDA_INTR", valueProviderCallback: _ => ReceivedDataInterrupt)
                .WithFlag(1, FieldMode.Read | FieldMode.WriteOneToClear, name: "THRE_INTR",
                    valueProviderCallback: _ => TransmitFifoEmptyInterrupt,
                    writeCallback: (_, value) => transmitFifoEmptyPending &= !value)
                .WithFlag(2, FieldMode.Read | FieldMode.WriteOneToClear, name: "LSR_INTR",
                    valueProviderCallback: _ => LineErrorInterrupt,
                    writeCallback: (_, value) => lineErrorPending &= !value)
                .WithFlag(3, FieldMode.Read | FieldMode.WriteOneToClear, name: "MSR_INTR")
                .WithFlag(4, FieldMode.Read | FieldMode.WriteOneToClear, name: "RX_TIMEOUT")
                .WithFlag(5, FieldMode.Read | FieldMode.WriteOneToClear, name: "DMA_RX_INTR")
                .WithFlag(6, FieldMode.Read | FieldMode.WriteOneToClear, name: "DMA_TX_INTR",
                    valueProviderCallback: _ => DmaTransmitInterrupt,
                    writeCallback: (_, value) => dmaTransmitPending &= !value)
                .WithReservedBits(7, 25)
                .WithWriteCallback((_, __) => UpdateInterrupts());

            Registers.Divisor.Define(this)
                .WithValueField(0, 16, out divisor, name: "DLX")
                .WithReservedBits(16, 16);

            Registers.FractionalDivisor.Define(this)
                .WithValueField(0, 3, out fractionalDivisor, name: "FDL")
                .WithReservedBits(3, 29);

            Registers.LowSpeedMode.Define(this)
                .WithTaggedFlag("LSM", 0)
                .WithReservedBits(1, 31);

            Registers.WakeSleepEnable.Define(this)
                .WithTaggedFlag("WAKE_SLEEP_EN", 0)
                .WithReservedBits(1, 31);

            Registers.Enable.Define(this)
                .WithFlag(0, out enabled, name: "UART_EN")
                .WithReservedBits(1, 31);

            Registers.DmaReceiveAddress.Define(this)
                .WithTag("xDMA_RX_ADDR", 0, 32);

            Registers.DmaReceiveLength.Define(this)
                .WithTag("xDMA_RX_LEN", 0, 32);

            Registers.DmaTransmitAddress.Define(this)
                .WithValueField(0, 32, out dmaTransmitAddress, name: "xDMA_TX_ADDR");

            Registers.DmaTransmitLength.Define(this)
                .WithValueField(0, 32, out dmaTransmitLength, name: "xDMA_TX_LEN");

            Registers.DmaReceiveBytesLeft.Define(this)
                .WithTag("xDMA_RX_RLEN", 0, 32);

            Registers.DmaTransmitBytesLeft.Define(this)
                .WithValueField(0, 32, FieldMode.Read, name: "xDMA_TX_RLEN", valueProviderCallback: _ => dmaBytesLeft);

            Registers.DmaReceiveEnable.Define(this)
                .WithTaggedFlag("xDMA_RX_ENABLE", 0)
                .WithReservedBits(1, 31);

            Registers.DmaTransmitEnable.Define(this)
                .WithFlag(0, name: "xDMA_TX_ENABLE",
                    writeCallback: (_, value) =>
                    {
                        dmaAddress = dmaTransmitAddress.Value;
                        dmaBytesLeft = value ? dmaTransmitLength.Value : 0;
                        AdvanceTransmitter();
                    })
                .WithReservedBits(1, 31);
        }

        private void WriteTransmitFifo(byte value)
        {
            if(transmitFifo.Count == FifoSize)
            {
                this.Log(LogLevel.Warning, "Transmit FIFO is full; dropping the character written: 0x{0:X}", value);
                return;
            }
            transmitFifo.Enqueue(value);
            AdvanceTransmitter();
        }

        private void AdvanceTransmitter()
        {
            RefillTransmitFifo();
            if(enabled.Value && !shiftRegister.HasValue && transmitFifo.Count > 0)
            {
                shiftRegister = transmitFifo.Dequeue();
                RefillTransmitFifo();
                transmitFifoEmptyPending |= transmitFifo.Count == 0;
                StartFrame(transmitTimer);
            }
            UpdateInterrupts();
        }

        private void RefillTransmitFifo()
        {
            if(dmaBytesLeft == 0)
            {
                return;
            }

            var count = Math.Min(dmaBytesLeft, (ulong)(FifoSize - transmitFifo.Count));
            foreach(var value in Machine.GetSystemBus(this).ReadBytes(dmaAddress, (int)count))
            {
                transmitFifo.Enqueue(value);
            }
            dmaAddress += count;
            dmaBytesLeft -= count;
            dmaTransmitPending |= dmaBytesLeft == 0;
        }

        private void FinishTransmission()
        {
            var character = shiftRegister.Value;
            shiftRegister = null;
            TransmitCharacter(character);
            AdvanceTransmitter();
        }

        private void ReceiveNextCharacter()
        {
            if(!incomingCharacters.TryDequeue(out var character))
            {
                return;
            }

            if(Count < FifoSize)
            {
                base.WriteChar(character);
            }
            else
            {
                overrunError.Value = true;
                lineErrorPending = true;
                UpdateInterrupts();
            }
            StartFrame(receiveTimer);
        }

        private void StartFrame(LimitTimer timer)
        {
            timer.Limit = CyclesPerFrame;
            timer.ResetValue();
            timer.Enabled = true;
        }

        private void SkipPolling()
        {
            if(pollingSkip != TimeInterval.Empty && Machine.GetSystemBus(this).TryGetCurrentCPU(out var cpu))
            {
                (cpu as BaseCPU)?.SkipTime(pollingSkip);
            }
        }

        private void UpdateInterrupts()
        {
            IRQ.Set(ReceivedDataInterrupt || TransmitFifoEmptyInterrupt || LineErrorInterrupt || DmaTransmitInterrupt);
        }

        private bool ReceivedDataInterrupt => receivedDataInterruptEnabled.Value && Count > 0;

        private bool TransmitFifoEmptyInterrupt => transmitFifoEmptyInterruptEnabled.Value && transmitFifoEmptyPending;

        private bool LineErrorInterrupt => lineErrorInterruptEnabled.Value && lineErrorPending;

        private bool DmaTransmitInterrupt => dmaTransmitInterruptEnabled.Value && dmaTransmitPending;

        private ulong CyclesPerBit => Math.Max(1, 8 * divisor.Value + fractionalDivisor.Value);

        private ulong CyclesPerFrame
        {
            get
            {
                var startBits = 1UL;
                var dataBits = 5 + wordLength.Value;
                var parityBits = parityEnabled.Value ? 1UL : 0;
                var stopBits = twoStopBits.Value ? 2UL : 1;
                return (startBits + dataBits + parityBits + stopBits) * CyclesPerBit;
            }
        }

        private IFlagRegisterField receivedDataInterruptEnabled;
        private IFlagRegisterField transmitFifoEmptyInterruptEnabled;
        private IFlagRegisterField lineErrorInterruptEnabled;
        private IFlagRegisterField dmaTransmitInterruptEnabled;
        private IValueRegisterField wordLength;
        private IFlagRegisterField twoStopBits;
        private IFlagRegisterField parityEnabled;
        private IFlagRegisterField evenParity;
        private IFlagRegisterField overrunError;
        private IValueRegisterField divisor;
        private IValueRegisterField fractionalDivisor;
        private IFlagRegisterField enabled;
        private IValueRegisterField dmaTransmitAddress;
        private IValueRegisterField dmaTransmitLength;

        private byte? shiftRegister;
        private uint? polledLineStatus;
        private ulong dmaAddress;
        private ulong dmaBytesLeft;
        private bool transmitFifoEmptyPending;
        private bool lineErrorPending;
        private bool dmaTransmitPending;

        private readonly ulong frequency;
        private readonly TimeInterval pollingSkip;
        private readonly LimitTimer transmitTimer;
        private readonly LimitTimer receiveTimer;
        private readonly Queue<byte> transmitFifo = new Queue<byte>();
        private readonly Queue<byte> incomingCharacters = new Queue<byte>();

        private const int FifoSize = 32;

        private enum Registers
        {
            Data = 0x00,
            InterruptEnable = 0x04,
            FifoControl = 0x08,
            LineControl = 0x0C,
            ModemControl = 0x10,
            LineStatus = 0x14,
            ModemStatus = 0x18,
            InterruptStatus = 0x1C,
            Divisor = 0x20,
            FractionalDivisor = 0x24,
            LowSpeedMode = 0x28,
            WakeSleepEnable = 0x2C,
            Enable = 0x30,
            DmaReceiveAddress = 0x34,
            DmaReceiveLength = 0x38,
            DmaTransmitAddress = 0x3C,
            DmaTransmitLength = 0x40,
            DmaReceiveBytesLeft = 0x44,
            DmaTransmitBytesLeft = 0x48,
            DmaReceiveEnable = 0x4C,
            DmaTransmitEnable = 0x50,
        }
    }
}
