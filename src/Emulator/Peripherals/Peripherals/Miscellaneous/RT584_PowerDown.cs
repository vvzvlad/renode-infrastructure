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

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // A reset requested through input 0 (software) or 1 (watchdog) keeps the retention registers and adds to the reset causes.
    // The reset pin and power-on clear both; a reset of the machine which nothing requested is a power-on.
    // Deep sleep, deep power down and their wake-up pins are not modelled.
    public class RT584_PowerDown : BasicDoubleWordPeripheral, IGPIOReceiver, IKnownSize
    {
        public RT584_PowerDown(IMachine machine) : base(machine)
        {
            ColdReset = new GPIO();
            retention = new IValueRegisterField[RetentionRegistersCount];
            DefineRegisters();
            resetCauses.Value = ResetCauses.PowerOn;
        }

        public override void Reset()
        {
            base.Reset();
            if(requestedCauses == 0)
            {
                requestedCauses = ResetCauses.PowerOn;
            }
            if((requestedCauses & (ResetCauses.PowerOn | ResetCauses.Pin)) != 0)
            {
                resetCauses.Value = 0;
                foreach(var register in retention)
                {
                    register.Value = 0;
                }
                ColdReset.Blink();
            }
            resetCauses.Value |= requestedCauses;
            requestedCauses = 0;
        }

        public void OnGPIO(int number, bool value)
        {
            if(number < 0 || number >= resetInputs.Length)
            {
                this.Log(LogLevel.Error, "Input {0} doesn't exist, only 0 to {1} do", number, resetInputs.Length - 1);
                return;
            }
            if(value)
            {
                RequestReset(resetInputs[number]);
            }
        }

        public void PinReset()
        {
            RequestReset(ResetCauses.Pin);
        }

        public void PowerOnReset()
        {
            RequestReset(ResetCauses.PowerOn);
        }

        public long Size => 0x1000;

        // Blinks at a reset by power-on or by the pin
        public GPIO ColdReset { get; }

        private void DefineRegisters()
        {
            Registers.ResetCause.Define(this, softResettable: false)
                .WithEnumField(0, 7, out resetCauses, FieldMode.Read, name: "RST_CAUSE")
                .WithReservedBits(7, 1)
                .WithValueField(8, 3, FieldMode.Read, valueProviderCallback: _ => BootStatus, name: "BOOT_STATUS")
                .WithReservedBits(11, 21);

            Registers.Command.Define(this)
                .WithFlag(0, FieldMode.Write, name: "CLR_RST_CAUSE", writeCallback: (_, value) =>
                {
                    if(value)
                    {
                        resetCauses.Value = 0;
                    }
                })
                .WithReservedBits(1, 15)
                .WithTaggedFlag("DPD_FLASH_DPD_EN", 16)
                .WithReservedBits(17, 7)
                .WithTaggedFlag("EN_UVL", 24)
                .WithTaggedFlag("UVL_OUT_VALID", 25)
                .WithTag("UVL_VTH", 26, 2)
                .WithReservedBits(28, 3)
                .WithTaggedFlag("UVH_DISABLE", 31);

            Registers.WakeUpEnable.Define(this)
                .WithTag("DPD_GPIO_EN", 0, 32);

            Registers.WakeUpPolarity.Define(this)
                .WithTag("DPD_GPIO_INV", 0, 32);

            Registers.Retention0.DefineMany(this, RetentionRegistersCount, (register, index) =>
                register.WithValueField(0, 32, out retention[index], name: $"DPD_RET{index}"),
                softResettable: false);
        }

        private void RequestReset(ResetCauses cause)
        {
            requestedCauses |= cause;
            this.GetMachine().RequestReset();
        }

        private ResetCauses requestedCauses;
        private IEnumRegisterField<ResetCauses> resetCauses;

        private readonly IValueRegisterField[] retention;

        private static readonly ResetCauses[] resetInputs = { ResetCauses.Software, ResetCauses.Watchdog };

        private const int RetentionRegistersCount = 4;
        private const ulong BootStatus = 7;

        [Flags]
        private enum ResetCauses
        {
            PowerOn = 1 << 0,
            Pin = 1 << 1,
            Watchdog = 1 << 4,
            Software = 1 << 5,
        }

        private enum Registers
        {
            ResetCause = 0x00,
            Command = 0x04,
            WakeUpEnable = 0x08,
            WakeUpPolarity = 0x0C,
            Retention0 = 0x10,
            Retention1 = 0x14,
            Retention2 = 0x18,
            Retention3 = 0x1C,
        }
    }
}
