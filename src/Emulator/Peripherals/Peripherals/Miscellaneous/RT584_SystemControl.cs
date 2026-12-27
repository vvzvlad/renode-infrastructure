//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // The pull resistors act on the GPIO port. The other settings are only stored.
    public class RT584_SystemControl : BasicDoubleWordPeripheral, IKnownSize
    {
        public RT584_SystemControl(IMachine machine, uint chipInfo = 0x05840001) : base(machine)
        {
            DefineRegisters(chipInfo);
            PulledUpPins = AllPins;
        }

        // It doesn't invoke `PullsChanged`: the port, reset together with this block, takes the pulls itself.
        public override void Reset()
        {
            base.Reset();
            PulledUpPins = AllPins;
        }

        public long Size => 0x1000;

        public uint PulledUpPins { get; private set; }

        public event Action PullsChanged;

        private void DefineRegisters(uint chipInfo)
        {
            Registers.ChipInfo.Define(this, chipInfo)
                .WithValueField(0, 8, FieldMode.Read, name: "CHIP_REV")
                .WithReservedBits(8, 8)
                .WithValueField(16, 16, FieldMode.Read, name: "CHIP_ID");

            Registers.ClockControl0.Define(this)
                .WithValueField(0, 2, name: "HCLK_SEL")
                .WithValueField(2, 2, name: "PER_CLK_SEL")
                .WithReservedBits(4, 2)
                .WithValueField(6, 2, name: "SLOW_CLK_SEL")
                .WithValueField(8, 3, name: "CFG_BBPLL_FREQ")
                .WithReservedBits(11, 4)
                .WithFlag(15, name: "CFG_BBPLL_EN")
                .WithReservedBits(16, 16);

            Registers.ClockControl1.Define(this)
                .WithValueField(0, 2, name: "UART0_CLK_SEL")
                .WithValueField(2, 2, name: "UART1_CLK_SEL")
                .WithValueField(4, 2, name: "UART2_CLK_SEL")
                .WithReservedBits(6, 2)
                .WithValueField(8, 6, name: "EXT_SLOW_CLK_SEL")
                .WithReservedBits(14, 2)
                .WithValueField(16, 2, name: "PWM0_CLK_SEL")
                .WithValueField(18, 2, name: "PWM1_CLK_SEL")
                .WithValueField(20, 2, name: "PWM2_CLK_SEL")
                .WithValueField(22, 2, name: "PWM3_CLK_SEL")
                .WithValueField(24, 2, name: "PWM4_CLK_SEL")
                .WithValueField(26, 2, name: "TIMER0_CLK_SEL")
                .WithValueField(28, 2, name: "TIMER1_CLK_SEL")
                .WithValueField(30, 2, name: "TIMER2_CLK_SEL");

            Registers.PowerState.Define(this)
                .WithTag("CFG_SET_LOWPOWER", 0, 3)
                .WithReservedBits(3, 29);

            Registers.GPIOPull0.DefineMany(this, PullRegistersCount, (register, registerIndex) =>
                register
                    .WithValueFields(0, BitsPerPull, PinsPerPullRegister, name: "GPIO_PULL_CTRL",
                        writeCallback: (index, _, value) => SetPull(registerIndex * PinsPerPullRegister + index, value))
                    .WithChangeCallback((_, __) => PullsChanged?.Invoke()),
                resetValue: 0x66666666);

            Registers.GPIODrive0.DefineMany(this, 2, (register, index) =>
                register.WithValueField(0, 32, name: $"GPIO_DRV_CTRL{index}"), resetValue: 0xFFFFFFFF);

            Registers.GPIOOpenDrain.Define(this)
                .WithValueField(0, 32, name: "GPIO_OD_CTRL");

            Registers.GPIOSchmitt.Define(this)
                .WithValueField(0, 32, name: "GPIO_EN_SCHMITT");

            Registers.GPIOFilter.Define(this)
                .WithValueField(0, 32, name: "GPIO_EN_FILTER");

            Registers.GPIOAnalog.Define(this, 0x3000)
                .WithValueField(0, 8, name: "GPIO_EN_AIO")
                .WithValueField(8, 4, name: "FLASH_SIO_PULL_EN")
                .WithValueField(12, 2, name: "FLASH_DRV_SEL")
                .WithReservedBits(14, 18);

            Registers.CacheControl.Define(this, 0x3)
                .WithFlag(0, name: "CACHE_EN")
                .WithFlag(1, name: "CACHE_WAY_1_EN")
                .WithReservedBits(2, 6)
                .WithFlag(8, name: "CACHE_WAY_0_CLR")
                .WithFlag(9, name: "CACHE_WAY_1_CLR")
                .WithReservedBits(10, 22);

            Registers.PWMSource.Define(this)
                .WithValueField(0, 2, name: "PWM0_SRC_SEL")
                .WithValueField(2, 2, name: "PWM1_SRC_SEL")
                .WithValueField(4, 2, name: "PWM2_SRC_SEL")
                .WithValueField(6, 2, name: "PWM3_SRC_SEL")
                .WithValueField(8, 2, name: "PWM4_SRC_SEL")
                .WithReservedBits(10, 22);

            Registers.SRAMLowPower0.DefineMany(this, 4, (register, index) =>
                register.WithValueField(0, 32, name: $"SRAM_LOWPOWER_{index}"));

            Registers.ClockControl2.Define(this, 0x00F77737)
                .WithValueField(0, 30, name: "EN_CK")
                .WithFlag(30, name: "EN_CK_DIV_32K")
                .WithFlag(31, name: "EN_RCO32K_DIV2");

            Registers.Test.Define(this)
                .WithTag("SYS_TEST", 0, 32);

            Registers.GPIOOutputMux0.DefineMany(this, 8, (register, index) =>
                register.WithValueField(0, 32, name: $"SYS_GPIO_OMUX{index}"));

            Registers.GPIOInputMux0.DefineMany(this, 8, (register, index) =>
                register.WithValueField(0, 32, name: $"SYS_GPIO_IMUX{index}"));
        }

        private void SetPull(int pin, ulong pull)
        {
            var mask = 1u << pin;
            PulledUpPins = (pull & PullMask) > PullDisabled ? PulledUpPins | mask : PulledUpPins & ~mask;
        }

        private const uint AllPins = 0xFFFFFFFF;
        private const int BitsPerPull = 4;
        private const int PinsPerPullRegister = 8;
        private const int PullRegistersCount = 4;
        private const ulong PullMask = 0x7;
        // 1 to 3 are pull-downs of different resistance, 5 to 7 are pull-ups
        private const ulong PullDisabled = 4;

        private enum Registers
        {
            ChipInfo = 0x00,
            ClockControl0 = 0x04,
            ClockControl1 = 0x08,
            PowerState = 0x0C,
            GPIOPull0 = 0x20,
            GPIOPull1 = 0x24,
            GPIOPull2 = 0x28,
            GPIOPull3 = 0x2C,
            GPIODrive0 = 0x30,
            GPIODrive1 = 0x34,
            GPIOOpenDrain = 0x38,
            GPIOSchmitt = 0x3C,
            GPIOFilter = 0x40,
            GPIOAnalog = 0x44,
            CacheControl = 0x48,
            PWMSource = 0x4C,
            SRAMLowPower0 = 0x50,
            SRAMLowPower1 = 0x54,
            SRAMLowPower2 = 0x58,
            SRAMLowPower3 = 0x5C,
            ClockControl2 = 0x60,
            Test = 0x64,
            GPIOOutputMux0 = 0x80,
            GPIOOutputMux1 = 0x84,
            GPIOOutputMux2 = 0x88,
            GPIOOutputMux3 = 0x8C,
            GPIOOutputMux4 = 0x90,
            GPIOOutputMux5 = 0x94,
            GPIOOutputMux6 = 0x98,
            GPIOOutputMux7 = 0x9C,
            GPIOInputMux0 = 0xA0,
            GPIOInputMux1 = 0xA4,
            GPIOInputMux2 = 0xA8,
            GPIOInputMux3 = 0xAC,
            GPIOInputMux4 = 0xB0,
            GPIOInputMux5 = 0xB4,
            GPIOInputMux6 = 0xB8,
            GPIOInputMux7 = 0xBC,
        }
    }
}
