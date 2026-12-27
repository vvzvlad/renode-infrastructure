//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Timers
{
    // Counts down from LOAD and expires after 0. A periodic timer goes on from LOAD, a free-running one from the top.
    // Counting up, the one-shot mode and the prescaler are not modelled.
    public class RT584_Timer32K : BasicDoubleWordPeripheral, IKnownSize
    {
        public RT584_Timer32K(IMachine machine, ulong frequency) : base(machine)
        {
            IRQ = new GPIO();
            timer = new LimitTimer(machine.ClockSource, frequency, this, "timer32k", limit: FreeRunningPeriod, eventEnabled: true);
            timer.LimitReached += OnExpired;
            DefineRegisters();
        }

        public override void Reset()
        {
            base.Reset();
            timer.Reset();
            IRQ.Unset();
        }

        public long Size => 0x1000;

        public GPIO IRQ { get; }

        private void DefineRegisters()
        {
            Registers.Load.Define(this)
                .WithValueField(0, 32, out load, name: "LOAD")
                .WithWriteCallback((_, __) =>
                {
                    if(timer.Enabled)
                    {
                        StartCounting();
                    }
                });

            Registers.Value.Define(this)
                .WithValueField(0, 32, FieldMode.Read, name: "VALUE",
                    valueProviderCallback: _ => timer.Enabled ? timer.Value - 1 : load.Value);

            Registers.Control.Define(this)
                .WithFlag(0, out countUp, name: "UP_COUNT")
                .WithFlag(1, out oneShot, name: "ONE_SHOT_EN")
                .WithValueField(2, 3, out prescale, name: "PRESCALE")
                .WithFlag(5, out interruptEnable, name: "INT_ENABLE")
                .WithFlag(6, out periodic, name: "MODE")
                .WithFlag(7, out enable, name: "EN")
                .WithFlag(8, out interruptStatus, FieldMode.Read, name: "INT_STATUS")
                .WithFlag(9, FieldMode.Read, name: "TIMER_ENABLE_STATUS", valueProviderCallback: _ => timer.Enabled)
                .WithReservedBits(10, 22)
                .WithWriteCallback((_, value) => UpdateTimer(value));

            Registers.Clear.Define(this)
                .WithValueField(0, 32, FieldMode.Write, name: "CLEAR", writeCallback: (_, __) =>
                {
                    interruptStatus.Value = false;
                    IRQ.Unset();
                });

            Registers.RepeatDelay.Define(this)
                .WithTag("INT_REPEAT_DELAY", 0, 16)
                .WithFlag(16, name: "INT_REPEAT_DELAY_DISABLE")
                .WithReservedBits(17, 15);

            Registers.Prescale.Define(this)
                .WithTag("PRESCALE", 0, 32);

            Registers.ExpiredValue.Define(this)
                .WithTag("EXPIRED_VALUE", 0, 32);
        }

        private void UpdateTimer(uint control)
        {
            var modeSupported = !countUp.Value && !oneShot.Value && prescale.Value == 0;
            if(enable.Value && !modeSupported)
            {
                this.Log(LogLevel.Error, "Only counting down without a prescaler, not one-shot, is modelled: CONTROL 0x{0:X}", control);
            }

            if(!enable.Value || !modeSupported)
            {
                timer.Enabled = false;
            }
            else if(!timer.Enabled)
            {
                StartCounting();
            }
            else
            {
                timer.Limit = Period;
            }
        }

        private void StartCounting()
        {
            // The first tick is a whole one
            timer.Reset();
            timer.Limit = Period;
            timer.Value = load.Value + 1;
            timer.Enabled = true;
        }

        private void OnExpired()
        {
            if(interruptEnable.Value)
            {
                interruptStatus.Value = true;
                IRQ.Set();
            }
        }

        private ulong Period => periodic.Value ? load.Value + 1 : FreeRunningPeriod;

        private IValueRegisterField load;
        private IValueRegisterField prescale;
        private IFlagRegisterField countUp;
        private IFlagRegisterField oneShot;
        private IFlagRegisterField interruptEnable;
        private IFlagRegisterField periodic;
        private IFlagRegisterField enable;
        private IFlagRegisterField interruptStatus;

        private readonly LimitTimer timer;

        private const ulong FreeRunningPeriod = 1UL << 32;

        private enum Registers
        {
            Load = 0x00,
            Value = 0x04,
            Control = 0x08,
            Clear = 0x0C,
            RepeatDelay = 0x10,
            Prescale = 0x14,
            ExpiredValue = 0x18,
        }
    }
}
