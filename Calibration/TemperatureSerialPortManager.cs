using System;
using System.Windows.Forms;

namespace 五通道自动测试.Calibration
{
    /// <summary>
    /// 温度串口管理器，负责管理温度串口通信
    /// </summary>
    public class TemperatureSerialPortManager
    {
        private readonly TemperatureSerialPort _temperatureSerialPort;
        private readonly Action<float> _temperatureUpdatedCallback;
        private readonly Action<string> _logMessageCallback;
        private readonly Action<ushort, byte> _eepromDataReceivedCallback;

        public TemperatureSerialPort TemperatureSerialPort => _temperatureSerialPort;

        /// <summary>
        /// 批量读取模式开关
        /// 开启后串口层不再逐条打日志、不再回抛数据接收事件
        /// </summary>
        public bool BatchReadMode
        {
            get => _temperatureSerialPort.BatchReadMode;
            set => _temperatureSerialPort.BatchReadMode = value;
        }

        /// <summary>
        /// 串口是否已打开
        /// </summary>
        public bool IsPortOpen => _temperatureSerialPort.IsOpen;

        /// <summary>
        /// 构造函数
        /// </summary>
        /// <param name="temperatureUpdatedCallback">温度更新回调</param>
        /// <param name="logMessageCallback">日志回调</param>
        /// <param name="eepromDataReceivedCallback">EEPROM数据接收回调</param>
        public TemperatureSerialPortManager(
            Action<float> temperatureUpdatedCallback,
            Action<string> logMessageCallback,
            Action<ushort, byte> eepromDataReceivedCallback)
        {
            _temperatureUpdatedCallback = temperatureUpdatedCallback;
            _logMessageCallback = logMessageCallback;
            _eepromDataReceivedCallback = eepromDataReceivedCallback;

            _temperatureSerialPort = new TemperatureSerialPort();
            _temperatureSerialPort.TemperatureUpdated += OnTemperatureUpdated;
            _temperatureSerialPort.LogMessage += OnLogMessage;
            _temperatureSerialPort.EepromDataReceived += OnEepromDataReceived;
        }

        /// <summary>
        /// 打开温度串口
        /// </summary>
        /// <param name="portName">串口名称</param>
        /// <returns>是否成功打开</returns>
        public bool OpenPort(string portName)
        {
            try
            {
                return _temperatureSerialPort.OpenPort(portName);
            }
            catch (Exception ex)
            {
                _logMessageCallback?.Invoke($"打开温度串口失败: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 关闭温度串口
        /// </summary>
        public void ClosePort()
        {
            try
            {
                _temperatureSerialPort.ClosePort();
            }
            catch (Exception ex)
            {
                _logMessageCallback?.Invoke($"关闭温度串口失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 读取MCU当前状态（含温度）
        /// </summary>
        /// <returns>解析出的温度（℃），失败返回null</returns>
        public float? ReadStatus()
        {
            try
            {
                return _temperatureSerialPort.ReadStatus();
            }
            catch (Exception ex)
            {
                _logMessageCallback?.Invoke($"读取状态失败: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 读取EEPROM值
        /// </summary>
        /// <param name="address">EEPROM地址</param>
        /// <returns>读取到的字节值，失败返回null</returns>
        public byte? ReadEEPROM(ushort address)
        {
            try
            {
                return _temperatureSerialPort.ReadEEPROM(address);
            }
            catch (Exception ex)
            {
                _logMessageCallback?.Invoke($"读取EEPROM失败: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 写入EEPROM值
        /// </summary>
        /// <param name="address">EEPROM地址</param>
        /// <param name="value">要写入的值</param>
        /// <returns>是否写入成功</returns>
        public bool WriteEEPROM(ushort address, byte value)
        {
            try
            {
                return _temperatureSerialPort.WriteEEPROM(address, value);
            }
            catch (Exception ex)
            {
                _logMessageCallback?.Invoke($"写入EEPROM失败: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// MCU软复位，使直写EEPROM的校准值生效
        /// </summary>
        /// <returns>是否发送成功</returns>
        public bool SoftReset()
        {
            try
            {
                return _temperatureSerialPort.SoftReset();
            }
            catch (Exception ex)
            {
                _logMessageCallback?.Invoke($"发送软复位命令失败: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 温度更新事件处理
        /// </summary>
        /// <param name="temperature">温度值</param>
        private void OnTemperatureUpdated(float temperature)
        {
            _temperatureUpdatedCallback?.Invoke(temperature);
        }

        /// <summary>
        /// 日志事件处理
        /// </summary>
        /// <param name="message">日志消息</param>
        private void OnLogMessage(string message)
        {
            _logMessageCallback?.Invoke(message);
        }

        /// <summary>
        /// EEPROM数据接收事件处理
        /// </summary>
        /// <param name="address">地址</param>
        /// <param name="value">值</param>
        private void OnEepromDataReceived(ushort address, byte value)
        {
            _eepromDataReceivedCallback?.Invoke(address, value);
        }

        /// <summary>
        /// 释放资源
        /// </summary>
        public void Dispose()
        {
            try
            {
                _temperatureSerialPort?.Dispose();
            }
            catch (Exception ex)
            {
                _logMessageCallback?.Invoke($"释放温度串口资源失败: {ex.Message}");
            }
        }
    }
}
