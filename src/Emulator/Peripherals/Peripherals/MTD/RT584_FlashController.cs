//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Memory;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.MTD
{
    // The contents of the flash change at the start of an operation. The core, whose code lies in the flash, executes nothing
    // from the end of the translation block that started the operation until the end of the operation.
    // The region "flash" is a window which reads the flash and ignores writes.
    // The read verification, writes of the status, the security registers' contents, suspending and the interrupt are not modelled.
    public class RT584_FlashController : BasicDoubleWordPeripheral, IKnownSize
    {
        public RT584_FlashController(IMachine machine, MappedMemory flash, BaseCPU cpu) : base(machine)
        {
            this.flash = flash;
            this.cpu = cpu;
            operationTimer = new LimitTimer(machine.ClockSource, 1000000, this, "operation", workMode: WorkMode.OneShot);
            stallTimer = new LimitTimer(machine.ClockSource, TimeInterval.TicksPerSecond, this, "stall", limit: 1, workMode: WorkMode.OneShot, eventEnabled: true);
            stallTimer.LimitReached += StallCPU;
            DefineRegisters();
        }

        public override void Reset()
        {
            base.Reset();
            operationTimer.Reset();
            stallTimer.Reset();
        }

        public override void WriteDoubleWord(long offset, uint value)
        {
            if(Busy)
            {
                this.Log(LogLevel.Error, "Register 0x{0:X} written while the flash is busy", offset);
                return;
            }
            base.WriteDoubleWord(offset, value);
        }

        [ConnectionRegion("flash")]
        public byte ReadByteFromFlash(long offset)
        {
            return flash.ReadByte(offset);
        }

        [ConnectionRegion("flash")]
        public void WriteByteToFlash(long offset, byte value)
        {
            LogIgnoredWrite(offset, value);
        }

        [ConnectionRegion("flash")]
        public ushort ReadWordFromFlash(long offset)
        {
            return flash.ReadWord(offset);
        }

        [ConnectionRegion("flash")]
        public void WriteWordToFlash(long offset, ushort value)
        {
            LogIgnoredWrite(offset, value);
        }

        [ConnectionRegion("flash")]
        public uint ReadDoubleWordFromFlash(long offset)
        {
            return flash.ReadDoubleWord(offset);
        }

        [ConnectionRegion("flash")]
        public void WriteDoubleWordToFlash(long offset, uint value)
        {
            LogIgnoredWrite(offset, value);
        }

        public long Size => 0x1000;

        private void DefineRegisters()
        {
            Registers.Command.Define(this)
                .WithEnumField(0, 8, out command, name: "COMMAND")
                .WithReservedBits(8, 24);

            Registers.FlashAddress.Define(this)
                .WithValueField(0, 32, out flashAddress, name: "FLASH_ADDR");

            Registers.Start.Define(this)
                .WithFlag(0, FieldMode.Write, name: "START", writeCallback: (_, value) =>
                {
                    if(value)
                    {
                        Start();
                    }
                })
                .WithReservedBits(1, 7)
                .WithFlag(8, FieldMode.Read, name: "BUSY", valueProviderCallback: _ => Busy)
                .WithReservedBits(9, 23);

            Registers.Status.Define(this)
                .WithTag("STATUS", 0, 32);

            Registers.FlashData.Define(this)
                .WithValueField(0, 8, out dataToWrite, name: "WRITE_DATA")
                .WithValueField(8, 8, out readData, name: "READ_DATA")
                .WithReservedBits(16, 16);

            Registers.MemoryAddress.Define(this)
                .WithValueField(0, 32, out memoryAddress, name: "MEM_ADDR");

            Registers.Control.Define(this, 0x1C1)
                .WithValueField(0, 32, name: "CONTROL_SET");

            Registers.CRC.Define(this)
                .WithTag("CRC", 0, 32);

            Registers.DeepPowerDownTiming.Define(this)
                .WithValueField(0, 32, name: "DPD");

            Registers.DeepPowerDownReleaseTiming.Define(this, 0x514)
                .WithValueField(0, 32, name: "RDPD");

            Registers.SuspendTiming.Define(this)
                .WithValueField(0, 32, name: "SUSPEND");

            Registers.ResumeTiming.Define(this)
                .WithValueField(0, 32, name: "RESUME");

            Registers.Instruction.Define(this)
                .WithTag("FLASH_INSTR", 0, 32);

            Registers.PageReadLength.Define(this, 0xFF)
                .WithValueField(0, 32, name: "PAGE_READ_WORD");

            Registers.FlashInfo.Define(this, FlashInfo)
                .WithValueField(0, 32, FieldMode.Read, name: "FLASH_INFO");

            Registers.Interrupt.Define(this)
                .WithValueField(0, 32, name: "FLASH_INT");

            Registers.Pattern.Define(this)
                .WithValueField(0, 32, out pattern, name: "PATTERN");
        }

        private void Start()
        {
            var unlocked = pattern.Value == UnlockPattern;
            pattern.Value = 0;
            if(!unlocked)
            {
                this.Log(LogLevel.Error, "Command 0x{0:X} started without the unlock pattern", (uint)command.Value);
                return;
            }

            var address = (uint)flashAddress.Value & (uint)(flash.Size - 1);
            var pageAddress = address & ~(PageSize - 1);
            switch(command.Value)
            {
            case Command.ReadByte:
                FinishByteRead(flash.ReadByte(address));
                break;
            case Command.ReadPage:
                FinishPageRead(flash.ReadBytes(pageAddress, (int)PageSize));
                break;
            case Command.ReadUniqueId:
                FinishPageRead(uniqueId);
                break;
            case Command.ReadStatus1:
                FinishByteRead(Status1);
                break;
            case Command.ReadStatus2:
                FinishByteRead(Status2);
                break;
            case Command.ReadSecurityPage:
                FinishPageRead(Enumerable.Repeat(ErasedByte, (int)PageSize).ToArray());
                break;
            case Command.WriteByte:
                Program(address, new[] { (byte)dataToWrite.Value });
                break;
            case Command.WritePage:
                Program(pageAddress, SystemBus.ReadBytes(memoryAddress.Value, (int)PageSize));
                break;
            case Command.EraseSector:
                Erase(address, 0x1000, SectorEraseMicroseconds);
                break;
            case Command.EraseBlock32K:
                Erase(address, 0x8000, Block32KEraseMicroseconds);
                break;
            case Command.EraseBlock64K:
                Erase(address, 0x10000, Block64KEraseMicroseconds);
                break;
            default:
                this.Log(LogLevel.Error, "Unknown flash command 0x{0:X}", (uint)command.Value);
                break;
            }
        }

        private void FinishByteRead(byte value)
        {
            readData.Value = value;
            StartOperation(ByteReadMicroseconds);
        }

        private void FinishPageRead(byte[] data)
        {
            SystemBus.WriteBytes(data, memoryAddress.Value);
            StartOperation(PageReadMicroseconds);
        }

        // Programming only clears bits
        private void Program(uint address, byte[] data)
        {
            var current = flash.ReadBytes(address, data.Length);
            flash.WriteBytes(address, data.Zip(current, (written, stored) => (byte)(written & stored)).ToArray());
            StartOperation(ProgramMicroseconds);
        }

        private void Erase(uint address, uint size, ulong microseconds)
        {
            flash.SetRange(address & ~(size - 1), size, ErasedByte);
            StartOperation(microseconds);
        }

        private void StartOperation(ulong microseconds)
        {
            operationTimer.Limit = microseconds;
            operationTimer.ResetValue();
            operationTimer.Enabled = true;
            // The core can be stalled only from its own thread, where a timer expires; the monitor writes registers from another one
            if(cpu.OnPossessedThread)
            {
                StallCPU();
            }
            else
            {
                stallTimer.ResetValue();
                stallTimer.Enabled = true;
            }
        }

        private void StallCPU()
        {
            cpu.SkipTime(TimeInterval.FromMicroseconds(operationTimer.Value));
        }

        private void LogIgnoredWrite(long offset, uint value)
        {
            this.Log(LogLevel.Warning, "Write of 0x{0:X} to the flash at 0x{1:X} ignored", value, offset);
        }

        private bool Busy => operationTimer.Enabled;

        private IBusController SystemBus => this.GetMachine().GetSystemBus(this);

        private IEnumRegisterField<Command> command;
        private IValueRegisterField flashAddress;
        private IValueRegisterField dataToWrite;
        private IValueRegisterField readData;
        private IValueRegisterField memoryAddress;
        private IValueRegisterField pattern;

        private readonly MappedMemory flash;
        private readonly BaseCPU cpu;
        private readonly LimitTimer operationTimer;
        private readonly LimitTimer stallTimer;

        private static readonly byte[] uniqueId = Enumerable.Range(1, 16).Select(x => (byte)x).ToArray();

        private const uint UnlockPattern = 0x52414254;
        private const uint PageSize = 256;
        private const byte ErasedByte = 0xFF;

        // GigaDevice GD25WQ80E of 1 MB, in four-line mode
        private const uint FlashInfo = 0x801465C8;
        private const byte Status1 = 0x00;
        private const byte Status2 = 0x02;

        private const ulong ByteReadMicroseconds = 2;
        private const ulong PageReadMicroseconds = 20;
        private const ulong ProgramMicroseconds = 1000;
        private const ulong SectorEraseMicroseconds = 38000;
        private const ulong Block32KEraseMicroseconds = 300000;
        private const ulong Block64KEraseMicroseconds = 500000;

        private enum Command
        {
            ReadByte = 0x00,
            ReadPage = 0x08,
            ReadUniqueId = 0x09,
            ReadStatus1 = 0x0D,
            ReadStatus2 = 0x0E,
            WriteByte = 0x10,
            WritePage = 0x18,
            EraseSector = 0x21,
            EraseBlock32K = 0x22,
            EraseBlock64K = 0x24,
            ReadSecurityPage = 0x48,
        }

        private enum Registers
        {
            Command = 0x00,
            FlashAddress = 0x04,
            Start = 0x08,
            Status = 0x0C,
            FlashData = 0x10,
            MemoryAddress = 0x14,
            Control = 0x18,
            CRC = 0x1C,
            DeepPowerDownTiming = 0x20,
            DeepPowerDownReleaseTiming = 0x24,
            SuspendTiming = 0x28,
            ResumeTiming = 0x2C,
            Instruction = 0x30,
            PageReadLength = 0x34,
            FlashInfo = 0x38,
            Interrupt = 0x40,
            Pattern = 0x44,
        }
    }
}
