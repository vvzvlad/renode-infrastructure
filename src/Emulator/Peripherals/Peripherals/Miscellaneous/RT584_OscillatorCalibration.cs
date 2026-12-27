//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // The calibration of the 32 kHz RC oscillator. It always runs exactly at its target, calibrated and locked.
    public class RT584_OscillatorCalibration : BasicDoubleWordPeripheral, IKnownSize
    {
        public RT584_OscillatorCalibration(IMachine machine) : base(machine)
        {
            DefineRegisters();
        }

        public long Size => 0x1000;

        private void DefineRegisters()
        {
            Registers.Configuration0.Define(this, DefaultTarget)
                .WithValueField(0, 18, out target, name: "CFG_CAL_TARGET")
                .WithReservedBits(18, 6)
                .WithFlag(24, name: "CFG_CAL_EN")
                .WithReservedBits(25, 7);

            Registers.Configuration1.Define(this)
                .WithValueField(0, 8, name: "CFG_CAL_LOCK_ERR")
                .WithValueField(8, 2, name: "CFG_CAL_AVG_COARSE")
                .WithValueField(10, 2, name: "CFG_CAL_AVG_FINE")
                .WithValueField(12, 2, name: "CFG_CAL_AVG_LOCK")
                .WithValueField(14, 2, name: "CFG_CAL_DLY")
                .WithValueField(16, 4, name: "CFG_CAL_FINE_GAIN")
                .WithValueField(20, 4, name: "CFG_CAL_LOCK_GAIN")
                .WithFlag(24, name: "CFG_CAL_TRACK_EN")
                .WithFlag(25, name: "CFG_CAL_SKIP_COARSE")
                .WithFlag(26, name: "CFG_CAL_BOUND_MODE")
                .WithFlag(27, name: "CFG_RC_SEL")
                .WithFlag(28, name: "EN_CK_CAL")
                .WithReservedBits(29, 3);

            Registers.Result0.Define(this)
                .WithValueField(0, 20, FieldMode.Read, name: "EST_RESULT", valueProviderCallback: _ => target.Value)
                .WithReservedBits(20, 4)
                .WithFlag(24, FieldMode.Read, name: "EST_RESULT_VALID", valueProviderCallback: _ => true)
                .WithReservedBits(25, 3)
                .WithFlag(28, FieldMode.Read, name: "CAL_BUSY", valueProviderCallback: _ => false)
                .WithFlag(29, FieldMode.Read, name: "CAL_LOCK", valueProviderCallback: _ => true)
                .WithFlag(30, FieldMode.Read, name: "CAL_TIMEOUT", valueProviderCallback: _ => false)
                .WithReservedBits(31, 1);

            Registers.Result1.Define(this)
                .WithTag("TUNE_FINE", 0, 8)
                .WithReservedBits(8, 8)
                .WithTag("TUNE_COARSE", 16, 2)
                .WithReservedBits(18, 14);
        }

        private IValueRegisterField target;

        // The cycles of the 32 MHz clock in 128 cycles of 32 kHz
        private const uint DefaultTarget = 128000;

        private enum Registers
        {
            Configuration0 = 0x00,
            Configuration1 = 0x04,
            Result0 = 0x08,
            Result1 = 0x0C,
        }
    }
}
