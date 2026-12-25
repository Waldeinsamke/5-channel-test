using System;

namespace 五通道自动测试.Calibration
{
    /// <summary>
    /// 校准参数类型
    /// </summary>
    public enum CalibrationParameter
    {
        /// <summary>DAC 高字节 (幅度)</summary>
        DacHigh = 1,
        /// <summary>DAC 低字节 (幅度)</summary>
        DacLow = 2,
        /// <summary>2261 高字节 (相位)</summary>
        XndHigh = 3,
        /// <summary>2261 低字节 (相位)</summary>
        XndLow = 4
    }

    /// <summary>
    /// 校准地址解析器
    /// 统一解析 CH5/CH8 × normal/antenna × 正常/36dB 四类组合下各校准参数的 EEPROM 地址
    /// 规则与校准界面显示的地址保持一致 (见 CalibrationUIUpdater.GetCurrentAddressForControl)
    /// </summary>
    public class CalibrationAddressResolver
    {
        private readonly CalibrationLogic _calibrationLogic;
        private readonly CalibrationAddressCalculator8 _addressCalculator8;
        private readonly string _channelMode;

        /// <summary>
        /// 构造函数
        /// </summary>
        /// <param name="calibrationLogic">五通道校准逻辑</param>
        /// <param name="addressCalculator8">八通道地址计算器</param>
        /// <param name="channelMode">通道模式 ("CH5" / "CH8")</param>
        public CalibrationAddressResolver(
            CalibrationLogic calibrationLogic,
            CalibrationAddressCalculator8 addressCalculator8,
            string channelMode)
        {
            _calibrationLogic = calibrationLogic;
            _addressCalculator8 = addressCalculator8;
            _channelMode = channelMode;
        }

        /// <summary>
        /// 获取指定校准参数的 EEPROM 地址
        /// </summary>
        /// <param name="parameter">校准参数类型</param>
        /// <param name="frequencyIndex">频点索引 (1-4)</param>
        /// <param name="temperatureIndex">温度索引 (1-31)</param>
        /// <param name="channel">通道号 (CH5: 1-5, CH8: 1-8)</param>
        /// <param name="mode">校准模式 ("normal" / "antenna")</param>
        /// <param name="useDb36">是否取 36dB 模式的地址 (天线模式不支持, 恒返回 0)</param>
        /// <returns>EEPROM 地址, 0 表示该模式下无此参数</returns>
        public ushort GetAddress(
            CalibrationParameter parameter,
            int frequencyIndex,
            int temperatureIndex,
            int channel,
            string mode,
            bool useDb36 = false)
        {
            bool isAntenna = mode == "antenna";

            if (_channelMode == "CH8")
            {
                return GetCh8Address(parameter, frequencyIndex, temperatureIndex, channel, isAntenna, useDb36);
            }

            return GetCh5Address(parameter, frequencyIndex, temperatureIndex, channel, isAntenna, useDb36);
        }

        /// <summary>
        /// 获取五通道模式下的地址
        /// </summary>
        private ushort GetCh5Address(
            CalibrationParameter parameter,
            int frequencyIndex,
            int temperatureIndex,
            int channel,
            bool isAntenna,
            bool useDb36)
        {
            if (channel < 1 || channel > 5)
            {
                return 0;
            }

            int startIndex = _calibrationLogic.GetStartIndexByChannel(channel);

            if (isAntenna)
            {
                // 天线模式: 5 个 DAC 高字节 + 10 个 2261 字节, 按固定映射表分布
                int antennaIndex = GetCh5AntennaIndex(parameter, channel);
                if (antennaIndex <= 0)
                {
                    return 0;
                }

                _calibrationLogic.CalculateAntennaAddresses(frequencyIndex, temperatureIndex);
                return (ushort)_calibrationLogic.GetAntennaAddressDecimal(antennaIndex);
            }

            // 正常模式: 索引 1-10 为 DAC 高低字节, 11-20 为 2261 高低字节
            int normalIndex = parameter switch
            {
                CalibrationParameter.DacHigh => startIndex,
                CalibrationParameter.DacLow => startIndex + 1,
                CalibrationParameter.XndHigh => startIndex + 10,
                CalibrationParameter.XndLow => startIndex + 11,
                _ => 0
            };

            if (normalIndex <= 0)
            {
                return 0;
            }

            if (useDb36)
            {
                _calibrationLogic.CalculateDb36Addresses(frequencyIndex, temperatureIndex);
                return (ushort)_calibrationLogic.GetDb36AddressDecimal(normalIndex);
            }

            _calibrationLogic.CalculateNormalAddresses(frequencyIndex, temperatureIndex);
            return (ushort)_calibrationLogic.GetNormalAddressDecimal(normalIndex);
        }

        /// <summary>
        /// 获取八通道模式下的地址
        /// </summary>
        private ushort GetCh8Address(
            CalibrationParameter parameter,
            int frequencyIndex,
            int temperatureIndex,
            int channel,
            bool isAntenna,
            bool useDb36)
        {
            if (channel < 1 || channel > 8)
            {
                return 0;
            }

            if (isAntenna)
            {
                // 天线模式无 36dB 地址
                if (useDb36)
                {
                    return 0;
                }

                int antennaIndex = parameter switch
                {
                    CalibrationParameter.DacHigh => _addressCalculator8.GetAntennaAddressIndex(channel, 1),
                    CalibrationParameter.XndHigh => _addressCalculator8.GetAntennaAddressIndex(channel, 3),
                    CalibrationParameter.XndLow => _addressCalculator8.GetAntennaAddressIndex(channel, 4),
                    _ => 0
                };

                if (antennaIndex <= 0)
                {
                    return 0;
                }

                _addressCalculator8.CalculateAntennaAddresses(frequencyIndex, temperatureIndex);
                return (ushort)_addressCalculator8.GetAntennaAddressDecimal(antennaIndex);
            }

            int paramType = parameter switch
            {
                CalibrationParameter.DacHigh => 1,
                CalibrationParameter.DacLow => 2,
                CalibrationParameter.XndHigh => 3,
                CalibrationParameter.XndLow => 4,
                _ => 0
            };

            int normalIndex = _addressCalculator8.GetNormalAddressIndex(channel, paramType);
            if (normalIndex <= 0)
            {
                return 0;
            }

            if (useDb36)
            {
                _addressCalculator8.CalculateDb36Addresses(frequencyIndex, temperatureIndex);
                return (ushort)_addressCalculator8.GetDb36AddressDecimal(normalIndex);
            }

            _addressCalculator8.CalculateNormalAddresses(frequencyIndex, temperatureIndex);
            return (ushort)_addressCalculator8.GetNormalAddressDecimal(normalIndex);
        }

        /// <summary>
        /// 获取五通道天线模式下的参数索引映射
        /// 与校准界面显示的地址规则完全一致
        /// </summary>
        /// <param name="parameter">校准参数类型</param>
        /// <param name="channel">通道号 (1-5)</param>
        /// <returns>天线模式下的索引, 0 表示该通道无此参数</returns>
        private int GetCh5AntennaIndex(CalibrationParameter parameter, int channel)
        {
            return parameter switch
            {
                CalibrationParameter.DacHigh => channel switch
                {
                    3 => 1,
                    1 => 2,
                    2 => 3,
                    4 => 4,
                    5 => 5,
                    _ => 0
                },
                CalibrationParameter.XndHigh => channel switch
                {
                    3 => 6,
                    1 => 8,
                    2 => 10,
                    4 => 12,
                    5 => 14,
                    _ => 0
                },
                CalibrationParameter.XndLow => channel switch
                {
                    3 => 7,
                    1 => 9,
                    2 => 11,
                    4 => 13,
                    5 => 15,
                    _ => 0
                },
                // 天线模式无 DAC 低字节
                _ => 0
            };
        }
    }
}
