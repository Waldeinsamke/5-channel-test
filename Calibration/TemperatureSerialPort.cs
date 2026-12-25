using System;
using System.Collections.Generic;
using System.IO.Ports;
using System.Threading;

namespace 五通道自动测试.Calibration
{
    /// <summary>
    /// 温度串口管理类，专门用于处理温度传感器的串口通信
    /// A207B 新协议帧格式：0x0D | CMD | LEN | DATA... | 0x0A
    /// 多字节字段为大端（高字节在前），LEN 为 DATA 字节数
    /// </summary>
    public class TemperatureSerialPort : IDisposable
    {
        // ===== A207B 协议常量 =====
        private const byte FRAME_HEAD = 0x0D;       // 帧头
        private const byte FRAME_TAIL = 0x0A;       // 帧尾
        private const byte CMD_READ_STATUS = 0x10;   // 读状态（含温度）
        private const byte CMD_READ_EEPROM = 0x50;  // 读EEPROM
        private const byte CMD_WRITE_EEPROM = 0x51; // 写EEPROM
        private const byte CMD_SOFT_RESET = 0xA5;   // MCU软复位（无应答）

        private const byte STATUS_OK = 0x00;        // 成功应答
        private const byte STATUS_NACK = 0xEE;      // 异常/NACK应答

        private const int FRAME_HEADER_SIZE = 3;     // 帧头 + CMD + LEN
        private const int FRAME_TAIL_SIZE = 1;       // 帧尾
        private const int EEPROM_READ_LENGTH = 1;    // 单次读取字节数
        private const int RESPONSE_TIMEOUT_MS = 1000;
        private const int STATUS_DATA_LENGTH = 8;    // 0x10读状态应答的DATA字节数

        // 0x10读状态应答DATA中的温度字节索引
        private const int STATUS_TEMP_BYTE1_INDEX = 4;
        private const int STATUS_TEMP_BYTE2_INDEX = 5;

        private SerialPort? _serialPort;
        private float _latestTemperature;
        private readonly object _temperatureLock = new object();
        private readonly object _lockObject = new object();   // 串口发送互斥锁
        private readonly object _stateLock = new object();    // 状态锁（读请求队列 / 写应答状态）
        private bool _disposed = false; // 资源是否已释放的标志
        private readonly byte[] _receiveBuffer = new byte[256]; // 接收数据缓冲区
        private int _bufferLength = 0; // 缓冲区有效数据长度

        private readonly List<PendingRead> _pendingReads = new List<PendingRead>();
        private readonly AutoResetEvent _writeAckEvent = new AutoResetEvent(false);
        private byte _lastWriteStatus = 0xFF; // 0x00成功 0xEE失败 0xFF未收到应答

        private readonly AutoResetEvent _statusEvent = new AutoResetEvent(false);
        private byte[]? _lastStatusData = null; // 最近一次0x10读状态应答的DATA

        /// <summary>
        /// 待完成的读EEPROM请求，用于把应答数据关联回请求地址
        /// </summary>
        private class PendingRead
        {
            public ushort Address;
            public byte Value;
            public readonly ManualResetEventSlim Completed = new ManualResetEventSlim(false);
        }

        /// <summary>
        /// 温度更新事件，当收到新的温度数据时触发
        /// </summary>
        public event Action<float>? TemperatureUpdated;

        /// <summary>
        /// 日志事件，当有串口相关信息需要记录时触发
        /// </summary>
        public event Action<string>? LogMessage;

        /// <summary>
        /// EEPROM数据接收事件，当收到EEPROM响应时触发
        /// </summary>
        public event Action<ushort, byte>? EepromDataReceived;

        /// <summary>
        /// 批量读取模式开关
        /// 开启后抑制逐条收发日志与 EepromDataReceived 事件，避免上千次连续读取时界面卡死
        /// </summary>
        public bool BatchReadMode { get; set; }

        /// <summary>
        /// 串口是否已打开
        /// </summary>
        public bool IsOpen => _serialPort != null && _serialPort.IsOpen;

        /// <summary>
        /// 初始化温度串口管理器
        /// </summary>
        public TemperatureSerialPort()
        {
            _latestTemperature = 0;
        }

        /// <summary>
        /// 打开温度串口
        /// </summary>
        /// <param name="portName">串口名称</param>
        /// <returns>是否成功打开串口</returns>
        public bool OpenPort(string portName)
        {
            try
            {
                if (_serialPort?.IsOpen == true)
                {
                    ClosePort();
                }

                _serialPort = new SerialPort(portName, 115200)
                {
                    DataBits = 8,
                    StopBits = StopBits.One,
                    Parity = Parity.None,
                    Handshake = Handshake.None,
                    ReadTimeout = 1000,
                    WriteTimeout = 1000,
                    ReceivedBytesThreshold = 2
                };

                _serialPort.DataReceived += SerialPort_DataReceived;
                _serialPort.Open();

                // 触发日志事件，记录串口打开成功
                LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] 温度串口 {portName} 已打开");

                return true;
            }
            catch (Exception ex)
            {
                // 触发日志事件，记录串口打开失败
                LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] 打开温度串口失败: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 关闭温度串口
        /// </summary>
        public void ClosePort()
        {
            if (_serialPort?.IsOpen == true)
            {
                string portName = _serialPort.PortName;
                _serialPort.DataReceived -= SerialPort_DataReceived;
                _serialPort.Close();
                _serialPort.Dispose();

                // 触发日志事件，记录串口关闭
                LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] 温度串口 {portName} 已关闭");
            }

            _serialPort = null;
        }

        /// <summary>
        /// 串口数据接收事件
        /// </summary>
        private void SerialPort_DataReceived(object sender, SerialDataReceivedEventArgs e)
        {
            try
            {
                if (_serialPort == null || !_serialPort.IsOpen)
                    return;

                int bytesToRead = _serialPort.BytesToRead;
                if (bytesToRead <= 0)
                    return;

                if (_bufferLength + bytesToRead > _receiveBuffer.Length)
                {
                    Array.Clear(_receiveBuffer, 0, _receiveBuffer.Length);
                    _bufferLength = 0;
                    return;
                }

                int bytesRead = _serialPort.Read(_receiveBuffer, _bufferLength, bytesToRead);
                _bufferLength += bytesRead;

                ProcessBuffer();
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] 串口数据接收异常: {ex.Message}");
            }
        }

        /// <summary>
        /// 处理缓冲区中的数据
        /// A207B 协议帧以 0x0D 开头，按 LEN 确定整帧长度并校验帧尾 0x0A
        /// A208适配：MCU不再被动推送温度，温度需主动发送0x10读状态命令获取
        /// </summary>
        private void ProcessBuffer()
        {
            while (_bufferLength >= 2)
            {
                if (_receiveBuffer[0] == FRAME_HEAD)
                {
                    // 需要至少拿到 LEN 字节才能确定帧长
                    if (_bufferLength < FRAME_HEADER_SIZE)
                        return;

                    int dataLength = _receiveBuffer[2];
                    int frameLength = FRAME_HEADER_SIZE + dataLength + FRAME_TAIL_SIZE;

                    if (_bufferLength < frameLength)
                        return; // 帧未收全，等待后续数据

                    if (_receiveBuffer[frameLength - 1] != FRAME_TAIL)
                    {
                        // 帧尾不匹配，说明不是有效协议帧，丢弃1字节重新同步
                        ShiftBuffer(1);
                        continue;
                    }

                    byte[] frame = new byte[frameLength];
                    Array.Copy(_receiveBuffer, frame, frameLength);
                    ShiftBuffer(frameLength);

                    ProcessProtocolFrame(frame);
                    continue;
                }

                // A208适配：无被动温度推送，此处原有的2字节温度解析已停用。
                // 非协议帧数据直接丢弃1字节并重新同步，避免与协议应答流混淆。
                ShiftBuffer(1);
            }
        }

        /// <summary>
        /// 从接收缓冲区移除指定长度的数据
        /// </summary>
        private void ShiftBuffer(int count)
        {
            Array.Copy(_receiveBuffer, count, _receiveBuffer, 0, _bufferLength - count);
            _bufferLength -= count;
        }

        /// <summary>
        /// 解析并分发A207B协议应答帧
        /// </summary>
        private void ProcessProtocolFrame(byte[] frame)
        {
            byte cmd = frame[1];
            byte[] data = new byte[frame.Length - FRAME_HEADER_SIZE - FRAME_TAIL_SIZE];
            Array.Copy(frame, FRAME_HEADER_SIZE, data, 0, data.Length);

            // 日志放在分发之前，保证日志顺序与实际时序一致
            // 接收线程不做UI同步调用，避免与等待应答的UI线程互锁
            // 批量读取模式下抑制逐帧日志，避免上千帧把日志框刷爆
            if (!BatchReadMode)
            {
                LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] 收到协议帧: {BitConverter.ToString(frame).Replace("-", " ")}");
            }

            switch (cmd)
            {
                case CMD_READ_STATUS:
                    // 应答：0D 10 08 <8字节DATA> 0A
                    lock (_stateLock)
                    {
                        _lastStatusData = data;
                    }
                    _statusEvent.Set();
                    break;

                case CMD_READ_EEPROM:
                    // 应答：0D 50 LEN <数据...> 0A
                    if (data.Length >= 1)
                    {
                        CompletePendingRead(data[0]);
                    }
                    break;

                case CMD_WRITE_EEPROM:
                    // 应答：0D 51 01 00/EE 0A
                    if (data.Length >= 1)
                    {
                        lock (_stateLock)
                        {
                            _lastWriteStatus = data[0];
                        }
                        _writeAckEvent.Set();
                    }
                    break;

                default:
                    LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] 未处理的应答命令: 0x{cmd:X2}");
                    break;
            }
        }

        /// <summary>
        /// 完成一个待处理的读EEPROM请求
        /// </summary>
        private void CompletePendingRead(byte value)
        {
            PendingRead? pending = null;
            lock (_stateLock)
            {
                if (_pendingReads.Count > 0)
                {
                    pending = _pendingReads[0];
                    _pendingReads.RemoveAt(0);
                }
            }

            if (pending == null)
            {
                LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] 收到EEPROM读应答但无匹配请求，值: 0x{value:X2}");
                return;
            }

            pending.Value = value;
            pending.Completed.Set();
        }

        /// <summary>
        /// 移除指定的待处理读请求（读失败或超时后调用）
        /// </summary>
        private void RemovePendingRead(PendingRead pending)
        {
            lock (_stateLock)
            {
                _pendingReads.Remove(pending);
            }
        }

        /// <summary>
        /// 处理温度传感器原始数据（旧协议：MCU被动推送的2字节原始数据）
        /// A208适配：MCU不再被动推送温度，温度需主动发送0x10读状态命令获取，
        /// 本方法及其调用点已停用，保留代码仅作参考。
        /// 旧解析规则：16位有符号整数，低4位为小数位，实际温度 = 原始值 / 16
        /// 注意：A208的0x10读状态应答温度为 int16大端 / 10，与此旧规则不同，
        ///      新协议解析见 ParseTemperature 方法。
        /// </summary>
        /// <param name="data">原始字节数组（2字节）</param>
        private void ProcessTemperatureData(byte[] data)
        {
            // A208适配：已停用，不再解析被动温度数据
            /*
            if (data.Length != 2)
                return;

            try
            {
                // 过滤无效数据
                if (data[0] == 0xFE && data[1] == 0xFE)
                {
                    return;
                }

                // 转换为16位有符号整数
                short rawValue = (short)((data[0] << 8) | data[1]);

                // 容错处理：如果大端序无效，尝试小端序
                if (rawValue < -960 || rawValue > 1600)
                {
                    short rawValueSwapped = (short)((data[1] << 8) | data[0]);
                    if (rawValueSwapped >= -960 && rawValueSwapped <= 1600)
                    {
                        rawValue = rawValueSwapped;
                    }
                }

                // 验证数据有效性（温度范围：-60℃ 到 100℃）
                if (rawValue >= -960 && rawValue <= 1600)
                {
                    // 计算实际温度：原始值 / 16.0
                    float temperature = rawValue / 16.0f;

                    lock (_temperatureLock)
                    {
                        _latestTemperature = temperature;
                    }

                    // 触发日志事件，记录温度数据
                    LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] 原始数据: 0x{data[0]:X2} 0x{data[1]:X2}");

                    // 触发温度更新事件
                    TemperatureUpdated?.Invoke(temperature);
                }
                else
                {
                    // 触发日志事件，记录无效温度数据
                    LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] 原始数据: 0x{data[0]:X2} 0x{data[1]:X2}, 无效数据范围");
                }
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] 温度数据解析错误: {ex.Message}");
            }
            */
        }

        /// <summary>
        /// 构建A207B协议帧
        /// </summary>
        /// <param name="cmd">命令字</param>
        /// <param name="data">数据域</param>
        /// <returns>完整帧</returns>
        private static byte[] BuildFrame(byte cmd, byte[] data)
        {
            byte[] frame = new byte[FRAME_HEADER_SIZE + data.Length + FRAME_TAIL_SIZE];
            frame[0] = FRAME_HEAD;
            frame[1] = cmd;
            frame[2] = (byte)data.Length;
            Array.Copy(data, 0, frame, FRAME_HEADER_SIZE, data.Length);
            frame[frame.Length - 1] = FRAME_TAIL;
            return frame;
        }

        /// <summary>
        /// 读取EEPROM数据
        /// 请求帧：0D 50 03 [地址高] [地址低] 01 0A（读取1字节）
        /// 应答帧：0D 50 01 [值] 0A
        /// </summary>
        /// <param name="address">16位地址</param>
        /// <returns>读取到的字节值，失败返回null</returns>
        public byte? ReadEEPROM(ushort address)
        {
            PendingRead pending = new PendingRead { Address = address };

            // 1. 先把请求入队，再写串口，保证应答到达时一定能找到匹配的请求
            lock (_stateLock)
            {
                _pendingReads.Add(pending);
            }

            byte[] readCommand = BuildFrame(CMD_READ_EEPROM, new byte[]
            {
                (byte)((address >> 8) & 0xFF),
                (byte)(address & 0xFF),
                EEPROM_READ_LENGTH
            });

            // 2. 写串口（不持有_stateLock，避免与接收线程争锁）
            lock (_lockObject)
            {
                try
                {
                    if (_serialPort == null || !_serialPort.IsOpen)
                    {
                        LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] 串口未打开，无法读取EEPROM数据");
                        RemovePendingRead(pending);
                        return null;
                    }

                    _serialPort.Write(readCommand, 0, readCommand.Length);
                }
                catch (Exception ex)
                {
                    LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] EEPROM读取失败: {ex.Message}");
                    RemovePendingRead(pending);
                    return null;
                }
            }

            if (!BatchReadMode)
            {
                LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] 发送EEPROM读命令: {BitConverter.ToString(readCommand).Replace("-", " ")}");
            }

            // 3. 等待应答（不持有任何锁，避免与接收线程互锁）
            if (!pending.Completed.Wait(RESPONSE_TIMEOUT_MS))
            {
                RemovePendingRead(pending);
                LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] EEPROM读取超时: 地址 0x{address:X4}");
                return null;
            }

            if (!BatchReadMode)
            {
                LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] 读取EEPROM成功: 地址0x{address:X4}, 值0x{pending.Value:X2}");
            }

            // 触发EEPROM数据接收事件（批量读取模式下不回写UI）
            if (!BatchReadMode)
            {
                EepromDataReceived?.Invoke(address, pending.Value);
            }

            return pending.Value;
        }

        /// <summary>
        /// 写入EEPROM数据
        /// 请求帧：0D 51 03 [地址高] [地址低] [值] 0A
        /// 应答帧：0D 51 01 00/EE 0A
        /// 注意：直写EEPROM不会更新MCU校准缓存，需软复位后才生效
        /// </summary>
        /// <param name="address">16位地址</param>
        /// <param name="value">要写入的字节值</param>
        /// <returns>是否写入成功</returns>
        public bool WriteEEPROM(ushort address, byte value)
        {
            byte[] writeCommand = BuildFrame(CMD_WRITE_EEPROM, new byte[]
            {
                (byte)((address >> 8) & 0xFF),
                (byte)(address & 0xFF),
                value
            });

            // 写串口（不持有_stateLock，避免与接收线程争锁）
            lock (_lockObject)
            {
                try
                {
                    if (_serialPort == null || !_serialPort.IsOpen)
                    {
                        LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] 串口未打开，无法写入EEPROM数据");
                        return false;
                    }

                    lock (_stateLock)
                    {
                        _lastWriteStatus = 0xFF;
                    }
                    _writeAckEvent.Reset();

                    _serialPort.Write(writeCommand, 0, writeCommand.Length);
                }
                catch (Exception ex)
                {
                    LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] EEPROM写入失败: {ex.Message}");
                    return false;
                }
            }

            LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] 发送EEPROM写命令: {BitConverter.ToString(writeCommand).Replace("-", " ")}");

            // 等待应答（不持有任何锁，避免与接收线程互锁）
            if (!_writeAckEvent.WaitOne(RESPONSE_TIMEOUT_MS))
            {
                LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] EEPROM写入应答超时: 地址0x{address:X4}, 值0x{value:X2}");
                return false;
            }

            byte status;
            lock (_stateLock)
            {
                status = _lastWriteStatus;
            }

            if (status == STATUS_OK)
            {
                LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] EEPROM写入成功，地址0x{address:X4}，值0x{value:X2}");
                return true;
            }

            LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] EEPROM写入失败(状态0x{status:X2})，地址0x{address:X4}，值0x{value:X2}");
            return false;
        }

        /// <summary>
        /// 读取MCU当前状态（含温度）
        /// 请求帧：0D 10 00 0A
        /// 应答帧：0D 10 08 <8字节DATA> 0A
        /// DATA布局：LD | D | ATTD | 总衰减 | 温度byte1 | 温度byte2 | 温度点索引 | 频点索引
        /// </summary>
        /// <returns>解析出的温度（℃），失败返回null</returns>
        public float? ReadStatus()
        {
            byte[] statusCommand = BuildFrame(CMD_READ_STATUS, Array.Empty<byte>());

            // 发送请求并清理上一次的应答
            lock (_lockObject)
            {
                try
                {
                    if (_serialPort == null || !_serialPort.IsOpen)
                    {
                        LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] 串口未打开，无法读取状态");
                        return null;
                    }

                    lock (_stateLock)
                    {
                        _lastStatusData = null;
                    }
                    _statusEvent.Reset();

                    _serialPort.Write(statusCommand, 0, statusCommand.Length);
                }
                catch (Exception ex)
                {
                    LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] 读取状态失败: {ex.Message}");
                    return null;
                }
            }

            LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] 发送状态读取命令: {BitConverter.ToString(statusCommand).Replace("-", " ")}");

            // 等待应答（不持有任何锁，避免与接收线程互锁）
            if (!_statusEvent.WaitOne(RESPONSE_TIMEOUT_MS))
            {
                LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] 状态读取超时");
                return null;
            }

            byte[]? data;
            lock (_stateLock)
            {
                data = _lastStatusData;
            }

            if (data == null || data.Length < STATUS_DATA_LENGTH)
            {
                LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] 状态应答数据长度异常");
                return null;
            }

            float temperature = ParseTemperature(data[STATUS_TEMP_BYTE1_INDEX], data[STATUS_TEMP_BYTE2_INDEX]);
            LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] 读取状态成功，温度: {temperature:F1}℃");

            lock (_temperatureLock)
            {
                _latestTemperature = temperature;
            }

            return temperature;
        }

        /// <summary>
        /// 解析温度字节为温度值
        /// 协议格式：int16 大端（高字节在前），实际温度 = 原始值 / 10
        /// 负温度使用二进制补码表示，解析时按有符号数取反
        /// 示例：00 FA → 250 / 10 = 25.0℃
        /// </summary>
        /// <param name="byte1">温度高位字节</param>
        /// <param name="byte2">温度低位字节</param>
        /// <returns>温度值（℃）</returns>
        private static float ParseTemperature(byte byte1, byte byte2)
        {
            // 按16位有符号数解析，负数通过补码自动取反
            short rawValue = (short)((byte1 << 8) | byte2);
            return rawValue / 10.0f;
        }

        /// <summary>
        /// MCU软复位
        /// 请求帧：0D A5 00 0A，设备复位后无返回帧
        /// </summary>
        /// <returns>是否发送成功</returns>
        public bool SoftReset()
        {
            lock (_lockObject)
            {
                try
                {
                    if (_serialPort == null || !_serialPort.IsOpen)
                    {
                        LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] 串口未打开，无法发送软复位命令");
                        return false;
                    }

                    byte[] resetCommand = BuildFrame(CMD_SOFT_RESET, Array.Empty<byte>());

                    _serialPort.Write(resetCommand, 0, resetCommand.Length);
                    LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] 发送MCU软复位命令: {BitConverter.ToString(resetCommand).Replace("-", " ")}");

                    // 复位会清除设备运行状态，未完成的读请求不再有应答
                    lock (_stateLock)
                    {
                        _pendingReads.Clear();
                    }

                    return true;
                }
                catch (Exception ex)
                {
                    LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] 发送软复位命令失败: {ex.Message}");
                    return false;
                }
            }
        }

        /// <summary>
        /// 释放资源
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// 受保护的Dispose方法，实现资源释放逻辑
        /// </summary>
        /// <param name="disposing">是否释放托管资源</param>
        protected virtual void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                if (disposing)
                {
                    // 释放托管资源
                    ClosePort();
                    _writeAckEvent.Dispose();
                }

                // 释放非托管资源（如果有）
                // 此处没有需要手动释放的非托管资源

                _disposed = true;
            }
        }

        /// <summary>
        /// 析构函数，确保资源被释放
        /// </summary>
        ~TemperatureSerialPort()
        {
            Dispose(false);
        }
    }
}
