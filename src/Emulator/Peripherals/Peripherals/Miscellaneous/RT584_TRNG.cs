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
    // An enabled generator always has a number ready and never fails its health test
    public class RT584_TRNG : BasicDoubleWordPeripheral, IKnownSize
    {
        public RT584_TRNG(IMachine machine) : base(machine)
        {
            DefineRegisters();
        }

        public long Size => 0x100;

        private void DefineRegisters()
        {
            Registers.Version.Define(this, 0x39304200)
                .WithValueField(0, 32, FieldMode.Read, name: "VERSION");

            Registers.Status.Define(this)
                .WithFlag(0, FieldMode.Read, name: "BUSY", valueProviderCallback: _ => false)
                .WithFlag(1, FieldMode.Read, name: "FIFO_CLEARED", valueProviderCallback: _ => true)
                .WithFlag(2, FieldMode.Read, name: "ENTROPY_SRC_AVAIL", valueProviderCallback: _ => enable.Value)
                .WithReservedBits(3, 5)
                .WithFlag(8, FieldMode.Read, name: "NOT_ENABLED", valueProviderCallback: _ => !enable.Value)
                .WithFlag(9, FieldMode.Read, name: "HEALTH_TEST_ACTIVE", valueProviderCallback: _ => false)
                .WithFlag(10, FieldMode.Read, name: "DATA_READY", valueProviderCallback: _ => enable.Value)
                .WithFlag(11, FieldMode.Read, name: "HALTED_ERROR", valueProviderCallback: _ => false)
                .WithReservedBits(12, 20);

            Registers.Control.Define(this, 0x2)
                .WithFlag(0, out enable, name: "ENABLE_TRNG_FUNCTION")
                .WithFlag(1, name: "ENABLE_TRNG_CLOCK")
                .WithFlag(2, name: "ENABLE_TRNG_RESV1")
                .WithFlag(3, name: "ENABLE_TRNG_RESV2")
                .WithReservedBits(4, 28);

            Registers.HealthTestClear.Define(this)
                .WithFlag(0, FieldMode.Write, name: "HTCLR")
                .WithReservedBits(1, 31);

            Registers.Data.Define(this)
                .WithValueField(0, 32, FieldMode.Read, name: "DATA",
                    valueProviderCallback: _ => enable.Value ? (uint)random.Next(int.MinValue, int.MaxValue) : 0);
        }

        private IFlagRegisterField enable;

        private readonly PseudorandomNumberGenerator random = EmulationManager.Instance.CurrentEmulation.RandomGenerator;

        private enum Registers
        {
            Version = 0x00,
            Status = 0x10,
            Control = 0x20,
            HealthTestClear = 0x6C,
            Data = 0x70,
        }
    }
}
