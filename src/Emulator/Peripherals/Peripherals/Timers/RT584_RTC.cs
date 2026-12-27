//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.Timers
{
    // The calendar goes on over a reset, only input 0, the reset by power-on or by the pin, starts it anew.
    // It counts exact seconds: the clock divisor is only stored.
    // Only the combined alarm with the full date is modelled, the interrupts of single units are not.
    public class RT584_RTC : BasicDoubleWordPeripheral, IGPIOReceiver, IKnownSize
    {
        public RT584_RTC(IMachine machine) : base(machine)
        {
            clockSource = machine.ClockSource;
            IRQ = new GPIO();
            alarmTimer = new LimitTimer(clockSource, TimeInterval.TicksPerSecond, this, "alarm", workMode: WorkMode.OneShot, eventEnabled: true);
            alarmTimer.LimitReached += () =>
            {
                combinedEvent.Value = true;
                UpdateInterrupt();
            };
            timeToLoad = new ulong[UnitsCount];
            alarmUnits = new IValueRegisterField[UnitsCount];
            alarmCombined = new IFlagRegisterField[UnitsCount];
            DefineRegisters();
            SetCalendar(epoch);
        }

        public override void Reset()
        {
            base.Reset();
            Array.Clear(timeToLoad, 0, timeToLoad.Length);
            millisecondToLoad = 0;
            alarm = null;
            alarmTimer.Reset();
            UpdateInterrupt();
        }

        public void OnGPIO(int number, bool value)
        {
            if(number != 0)
            {
                this.Log(LogLevel.Error, "Input {0} doesn't exist, only 0 does", number);
                return;
            }
            if(value)
            {
                SetCalendar(epoch);
            }
        }

        public long Size => 0x1000;

        public GPIO IRQ { get; }

        private void DefineRegisters()
        {
            Registers.Second.DefineMany(this, UnitsCount, (register, index) => register
                .WithValueField(0, 8, name: $"RTC_{(Unit)index}",
                    valueProviderCallback: _ => EncodeToBCD(GetUnit(Now, (Unit)index)),
                    writeCallback: (_, value) => timeToLoad[index] = value)
                .WithReservedBits(8, 24));

            Registers.Control.Define(this)
                .WithTag("RTC_SPEEDUP", 0, 6)
                .WithFlag(6, name: "RTC_LEAP_YEAR")
                .WithTaggedFlag("RTC_CLRPLS", 7)
                .WithFlag(8, name: "RTC_ENABLE")
                .WithReservedBits(9, 23);

            Registers.ClockDivisor.Define(this)
                .WithValueField(0, 24, name: "RTC_CLOCK_DIV")
                .WithReservedBits(24, 8);

            Registers.AlarmSecond.DefineMany(this, UnitsCount, (register, index) => register
                .WithValueField(0, 8, out alarmUnits[index], name: $"RTC_ALARM_{(Unit)index}")
                .WithTaggedFlag("ON_CHANGE", 8)
                .WithFlag(9, out alarmCombined[index], name: "COMBINED")
                .WithReservedBits(10, 22));

            Registers.InterruptControl.Define(this)
                .WithTaggedFlags("RTC_INT_UNIT", 0, UnitsCount)
                .WithFlag(6, out combinedEventEnable, name: "RTC_INT_EVENT")
                .WithTaggedFlag("RTC_INT_MSEC", 7)
                .WithReservedBits(8, 24)
                .WithWriteCallback((_, __) => UpdateInterrupt());

            Registers.InterruptStatus.Define(this)
                .WithTaggedFlags("RTC_INT_UNIT", 0, UnitsCount)
                .WithFlag(6, out combinedEvent, FieldMode.Read, name: "RTC_INT_EVENT")
                .WithTaggedFlag("RTC_INT_MSEC", 7)
                .WithReservedBits(8, 24);

            Registers.InterruptClear.Define(this)
                .WithIgnoredBits(0, UnitsCount)
                .WithFlag(6, FieldMode.Write, name: "RTC_INT_EVENT", writeCallback: (_, value) => combinedEvent.Value &= !value)
                .WithIgnoredBits(7, 1)
                .WithReservedBits(8, 24)
                .WithWriteCallback((_, __) => UpdateInterrupt());

            Registers.Load.Define(this)
                .WithFlag(0, FieldMode.Write, name: "RTC_LOAD_TIME", writeCallback: (_, value) =>
                {
                    if(value)
                    {
                        LoadCalendar();
                    }
                })
                .WithFlag(1, FieldMode.Write, name: "RTC_LOAD_ALARM", writeCallback: (_, value) =>
                {
                    if(value)
                    {
                        LoadAlarm();
                    }
                })
                .WithFlag(2, FieldMode.Write, name: "RTC_LOAD_DIVISOR")
                .WithReservedBits(3, 29)
                .WithWriteCallback((_, __) => ScheduleAlarm());

            Registers.Millisecond.Define(this)
                .WithValueField(0, 12, name: "RTC_MSECOND",
                    valueProviderCallback: _ => EncodeToBCD(Now.Millisecond),
                    writeCallback: (_, value) => millisecondToLoad = value)
                .WithReservedBits(12, 20);

            Registers.AlarmMillisecond.Define(this)
                .WithValueField(0, 12, out alarmMillisecond, name: "RTC_ALARM_MSECOND")
                .WithReservedBits(12, 20);
        }

        private void LoadCalendar()
        {
            if(TryGetDate(timeToLoad, millisecondToLoad, out var date))
            {
                SetCalendar(date);
            }
        }

        private void LoadAlarm()
        {
            alarm = null;
            // The lowest of the units an alarm leaves out is marked
            if(alarmCombined.Any(x => x.Value))
            {
                this.Log(LogLevel.Error, "Only an alarm with the full date is modelled");
                return;
            }
            var units = alarmUnits.Select(x => x.Value).ToArray();
            if(units.Any(x => x != 0) && TryGetDate(units, alarmMillisecond.Value, out var date))
            {
                alarm = date;
            }
        }

        private void ScheduleAlarm()
        {
            alarmTimer.Enabled = false;
            // An alarm at the current millisecond expires at once, one in the past never does
            if(alarm == null || alarm < Now)
            {
                return;
            }
            var ticksOfAlarm = (long)(alarm.Value - calendarStart).TotalMilliseconds * (long)TimeInterval.TicksPerMillisecond;
            alarmTimer.Limit = (ulong)Math.Max(1, ticksOfAlarm - (long)TicksSinceStart);
            alarmTimer.ResetValue();
            alarmTimer.Enabled = true;
        }

        private void SetCalendar(DateTime date)
        {
            calendarStart = date;
            calendarStartedAt = clockSource.CurrentValue;
        }

        private bool TryGetDate(ulong[] units, ulong millisecond, out DateTime date)
        {
            var values = units.Select(DecodeFromBCD).ToArray();
            try
            {
                date = new DateTime(FirstYear + values[(int)Unit.Year], values[(int)Unit.Month], values[(int)Unit.Day],
                    values[(int)Unit.Hour], values[(int)Unit.Minute], values[(int)Unit.Second], DecodeFromBCD(millisecond));
                return true;
            }
            catch(ArgumentOutOfRangeException)
            {
                this.Log(LogLevel.Error, "The registers hold no date: {0}", string.Join(", ", units.Select(x => $"0x{x:X}")));
                date = default(DateTime);
                return false;
            }
        }

        private void UpdateInterrupt()
        {
            IRQ.Set(combinedEvent.Value && combinedEventEnable.Value);
        }

        private static int GetUnit(DateTime date, Unit unit)
        {
            switch(unit)
            {
            case Unit.Second:
                return date.Second;
            case Unit.Minute:
                return date.Minute;
            case Unit.Hour:
                return date.Hour;
            case Unit.Day:
                return date.Day;
            case Unit.Month:
                return date.Month;
            case Unit.Year:
                return date.Year - FirstYear;
            default:
                throw new ArgumentException($"Unknown unit: {unit}");
            }
        }

        private static ulong EncodeToBCD(int value)
        {
            return (ulong)(value / 100) << 8 | BCDHelper.EncodeToBCD((byte)(value % 100));
        }

        private static int DecodeFromBCD(ulong value)
        {
            return (int)(value >> 8) * 100 + BCDHelper.DecodeFromBCD((byte)value);
        }

        private DateTime Now => calendarStart.AddMilliseconds(TicksSinceStart / TimeInterval.TicksPerMillisecond);

        private ulong TicksSinceStart => (clockSource.CurrentValue - calendarStartedAt).Ticks;

        private DateTime calendarStart;
        private TimeInterval calendarStartedAt;
        private DateTime? alarm;
        private ulong millisecondToLoad;

        private IValueRegisterField alarmMillisecond;
        private IFlagRegisterField combinedEvent;
        private IFlagRegisterField combinedEventEnable;

        private readonly IClockSource clockSource;
        private readonly LimitTimer alarmTimer;
        private readonly ulong[] timeToLoad;
        private readonly IValueRegisterField[] alarmUnits;
        private readonly IFlagRegisterField[] alarmCombined;

        private static readonly DateTime epoch = new DateTime(FirstYear, 1, 1);

        private const int FirstYear = 2000;
        private const int UnitsCount = 6;

        private enum Unit
        {
            Second,
            Minute,
            Hour,
            Day,
            Month,
            Year,
        }

        private enum Registers
        {
            Second = 0x00,
            Minute = 0x04,
            Hour = 0x08,
            Day = 0x0C,
            Month = 0x10,
            Year = 0x14,
            Control = 0x18,
            ClockDivisor = 0x1C,
            AlarmSecond = 0x20,
            AlarmMinute = 0x24,
            AlarmHour = 0x28,
            AlarmDay = 0x2C,
            AlarmMonth = 0x30,
            AlarmYear = 0x34,
            InterruptControl = 0x38,
            InterruptStatus = 0x3C,
            InterruptClear = 0x40,
            Load = 0x44,
            Millisecond = 0x48,
            AlarmMillisecond = 0x4C,
        }
    }
}
