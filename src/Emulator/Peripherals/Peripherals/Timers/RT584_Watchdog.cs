//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Timers
{
    // Resets the chip whether RESET_EN is set or not, as the chip does.
    // The interrupt, the lockout, the lower edge of the window and the counter of resets are not modelled.
    public class RT584_Watchdog : BasicDoubleWordPeripheral, IKnownSize
    {
        public RT584_Watchdog(IMachine machine, ulong frequency = 32000000) : base(machine)
        {
            this.frequency = frequency;
            clockSource = machine.ClockSource;
            ResetRequest = new GPIO();
            timer = new LimitTimer(clockSource, frequency, this, "watchdog", workMode: WorkMode.OneShot, eventEnabled: true);
            timer.LimitReached += OnTimerExpired;
            DefineRegisters();
        }

        public override void Reset()
        {
            base.Reset();
            timer.Reset();
        }

        public long Size => 0x1000;

        public GPIO ResetRequest { get; }

        private void DefineRegisters()
        {
            Registers.WindowMax.Define(this)
                .WithValueField(0, 32, out windowMax, name: "WIN_MAX")
                .WithWriteCallback((_, __) => Restart());

            Registers.Value.Define(this)
                .WithValueField(0, 32, FieldMode.Read, name: "VALUE",
                    valueProviderCallback: _ => timer.Enabled ? ClocksLeft / ClocksPerTick : windowMax.Value);

            Registers.Control.Define(this)
                .WithTaggedFlag("LOCKOUT", 0)
                .WithReservedBits(1, 4)
                .WithFlag(5, name: "RESET_EN")
                .WithTaggedFlag("INT_EN", 6)
                .WithFlag(7, out enable, name: "WDT_EN", changeCallback: (_, __) => Restart())
                .WithReservedBits(8, 24);

            Registers.Kick.Define(this)
                .WithValueField(0, 32, FieldMode.Write, name: "WDT_KICK", writeCallback: (_, value) =>
                {
                    // Software may kick in a tight loop, so the timer is left as it is; when it expires, it starts again for the time left
                    if(value == KickValue)
                    {
                        countingSince = clockSource.CurrentValue;
                    }
                });

            Registers.ResetsCounter.Define(this)
                .WithValueField(0, 8, FieldMode.Read, name: "RESET_OCCUR", valueProviderCallback: _ =>
                {
                    this.Log(LogLevel.Error, "The counter of resets is not modelled");
                    return 0;
                })
                .WithReservedBits(8, 24);

            Registers.Clear.Define(this)
                .WithValueField(0, 32, FieldMode.Write, name: "CLEAR");

            Registers.InterruptValue.Define(this)
                .WithValueField(0, 32, name: "INT_VALUE");

            Registers.WindowMin.Define(this)
                .WithTag("WIN_MIN", 0, 32);

            Registers.Prescale.Define(this)
                .WithValueField(0, 32, out prescale, name: "PRESCALE")
                .WithWriteCallback((_, __) => Restart());
        }

        private void Restart()
        {
            countingSince = clockSource.CurrentValue;
            StartTimer();
        }

        private void StartTimer()
        {
            timer.Limit = Math.Max(1, ClocksLeft);
            timer.ResetValue();
            timer.Enabled = enable.Value;
        }

        private void OnTimerExpired()
        {
            if(ClocksLeft > 0)
            {
                StartTimer();
                return;
            }
            this.Log(LogLevel.Info, "Watchdog reset");
            ResetRequest.Blink();
        }

        private ulong ClocksPerTick => prescale.Value + 1;

        private ulong ClocksLeft
        {
            get
            {
                var window = windowMax.Value * ClocksPerTick;
                var elapsed = (ulong)((clockSource.CurrentValue - countingSince).TotalSeconds * frequency);
                return window > elapsed ? window - elapsed : 0;
            }
        }

        private TimeInterval countingSince;

        private IValueRegisterField windowMax;
        private IValueRegisterField prescale;
        private IFlagRegisterField enable;

        private readonly ulong frequency;
        private readonly IClockSource clockSource;
        private readonly LimitTimer timer;

        private const ulong KickValue = 0xA5A5;

        private enum Registers
        {
            WindowMax = 0x00,
            Value = 0x04,
            Control = 0x08,
            Kick = 0x0C,
            ResetsCounter = 0x10,
            Clear = 0x14,
            InterruptValue = 0x18,
            WindowMin = 0x1C,
            Prescale = 0x20,
        }
    }
}
