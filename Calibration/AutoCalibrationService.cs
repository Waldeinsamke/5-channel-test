// AutoCalibrationService.cs 自动校准核心算法
/// <summary>
/// 五通道自动测试系统的自动校准模块
/// 算法移植自 A211 项目 Calibrator.cs，并针对本项目硬件做了增强：
///   1. 步长按误差比例计算并分档（|error|×2，大误差上限 30 / 小误差上限 10）
///   2. 调节方向自适应探测（真实测量反馈，不依赖固定假设）
///   3. 写入后软复位使 EEPROM 值生效（本项目直写 EEPROM 不更新 MCU 缓存）
///   4. 写入结果校验 + 读回校验
///   5. 支持取消，可在迭代中随时中止
///   6. 终检联合判定（幅度 + 相位同时达标才算成功）
///   7. 寄存器按 16 位组合量处理，规避高低字节越界回绕
/// </summary>
using System;
using System.Threading;
using System.Threading.Tasks;
using 五通道自动测试.Instruments;

namespace 五通道自动测试.Calibration
{
    /// <summary>
    /// 校准请求数据类
    /// </summary>
    public class CalibrationRequest
    {
        /// <summary>通道号 (1-5 或 1-8)</summary>
        public int Channel { get; set; }
        /// <summary>频点索引 (1-4)</summary>
        public int FrequencyIndex { get; set; }
        /// <summary>温度索引 (1-31)</summary>
        public int TemperatureIndex { get; set; }
        /// <summary>校准模式: normal-正常模式, antenna-天线模式</summary>
        public string Mode { get; set; } = "normal";
        /// <summary>目标幅度值 (dB)</summary>
        public double TargetAmplitude { get; set; }
        /// <summary>目标相位值 (度)</summary>
        public double TargetPhase { get; set; }
        /// <summary>误差阈值 (dB / 度)，0 表示使用服务默认值</summary>
        public double ErrorThreshold { get; set; }
        /// <summary>初始DAC高位值</summary>
        public byte InitialDacHigh { get; set; }
        /// <summary>初始DAC低位值</summary>
        public byte InitialDacLow { get; set; }
        /// <summary>初始XND高位值</summary>
        public byte InitialXndHigh { get; set; }
        /// <summary>初始XND低位值</summary>
        public byte InitialXndLow { get; set; }
        /// <summary>是否允许调整 DAC 低字节（A208 中 DAC Low 已弃用，保持 false）</summary>
        public bool AdjustDacLow { get; set; } = false;
    }

    /// <summary>
    /// 校准结果数据类
    /// </summary>
    public class CalibrationResult
    {
        /// <summary>校准是否成功</summary>
        public bool Success { get; set; }
        /// <summary>结果消息或错误信息</summary>
        public string Message { get; set; } = "";
        /// <summary>迭代次数</summary>
        public int Iterations { get; set; }
        /// <summary>最终幅度值 (dB)</summary>
        public double FinalAmplitude { get; set; }
        /// <summary>最终相位值 (度)</summary>
        public double FinalPhase { get; set; }
        /// <summary>最终DAC高位值</summary>
        public byte DacHigh { get; set; }
        /// <summary>最终DAC低位值</summary>
        public byte DacLow { get; set; }
        /// <summary>最终XND高位值</summary>
        public byte XndHigh { get; set; }
        /// <summary>最终XND低位值</summary>
        public byte XndLow { get; set; }
        /// <summary>是否被用户取消</summary>
        public bool Cancelled { get; set; }
    }

    /// <summary>
    /// 自动校准服务
    /// </summary>
    public class AutoCalibrationService
    {
        private readonly ZNB8 _znb8;
        private readonly TemperatureSerialPort _tempSerialPort;
        private readonly CalibrationAddressResolver _addressResolver;
        private readonly CalibrationLogic _calibrationLogic;
        private readonly string _channelMode;
        private CancellationTokenSource? _cts;
        /// <summary>当前校准请求上下文（供地址解析使用）</summary>
        private CalibrationRequest? _currentRequest;

        /// <summary>最大迭代次数</summary>
        public int MaxIterations { get; set; } = 50;
        /// <summary>幅度收敛容差 (dB)</summary>
        public double AmplitudeTolerance { get; set; } = 0.2;
        /// <summary>相位收敛容差 (度)</summary>
        public double PhaseTolerance { get; set; } = 0.4;
        /// <summary>每次迭代稳定等待时间 (毫秒)</summary>
        public int IterationSettleDelayMs { get; set; } = 1000;
        /// <summary>软复位后等待 MCU 重启的时间 (毫秒)</summary>
        public int SoftResetDelayMs { get; set; } = 500;
        /// <summary>normal 模式下是否同步写入 36dB 镜像地址</summary>
        public bool WriteDb36Mirror { get; set; } = true;
        /// <summary>写入后是否读回校验</summary>
        public bool VerifyAfterWrite { get; set; } = true;
        /// <summary>正常模式下 DAC 高字节上限</summary>
        public byte DacHighMaxNormal { get; set; } = 0x0F;
        /// <summary>天线模式下 DAC 高字节上限</summary>
        public byte DacHighMaxAntenna { get; set; } = 0xFF;
        /// <summary>校准值允许的最小值</summary>
        public byte MinCalibrationValue { get; set; } = 0x01;

        /// <summary>误差分档阈值：超过该值视为大误差</summary>
        private const double LARGE_ERROR_THRESHOLD = 5.0;
        /// <summary>大误差时幅度步长上限</summary>
        private const int MAX_STEP_AMPLITUDE = 30;
        /// <summary>大误差时相位步长上限</summary>
        private const int MAX_STEP_PHASE = 20;
        /// <summary>小误差时步长下限</summary>
        private const int MIN_STEP = 1;
        /// <summary>小误差时步长上限</summary>
        private const int MAX_SMALL_STEP = 10;

        /// <summary>日志消息事件</summary>
        public event Action<string>? LogMessage;
        /// <summary>进度变化事件 (当前步骤, 总步骤数)</summary>
        public event Action<int, int>? ProgressChanged;
        /// <summary>参数写入事件 (参数名, 参数值)</summary>
        public event Action<string, byte>? ParameterWritten;

        /// <summary>
        /// 构造函数
        /// </summary>
        public AutoCalibrationService(
            ZNB8 znb8,
            TemperatureSerialPort tempSerialPort,
            CalibrationLogic calibrationLogic,
            CalibrationAddressCalculator8 addressCalculator8,
            string channelMode)
        {
            _znb8 = znb8;
            _tempSerialPort = tempSerialPort;
            _channelMode = channelMode;
            _calibrationLogic = calibrationLogic;
            _addressResolver = new CalibrationAddressResolver(calibrationLogic, addressCalculator8, channelMode);
        }

        /// <summary>
        /// 取消当前校准
        /// </summary>
        public void Cancel()
        {
            _cts?.Cancel();
            LogMessage?.Invoke("已请求取消校准");
        }

        /// <summary>
        /// 执行自动校准：先幅度，后相位，最后联合终检
        /// </summary>
        public async Task<CalibrationResult> CalibrateAsync(CalibrationRequest request)
        {
            var result = new CalibrationResult();

            if (!ValidateRequest(request, out string validationError))
            {
                result.Success = false;
                result.Message = validationError;
                LogMessage?.Invoke($"校准参数校验失败: {validationError}");
                return result;
            }

            _cts?.Cancel();
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _currentRequest = request;

            try
            {
                LogMessage?.Invoke(
                    $"开始校准: 通道={request.Channel}, 频点={request.FrequencyIndex}, 温度={request.TemperatureIndex}, 模式={request.Mode}, " +
                    $"目标幅度={request.TargetAmplitude:F3}dB, 目标相位={request.TargetPhase:F3}°, 阈值={GetThreshold(request):F3}");

                ushort addrDacHigh = ResolveAddress(request, CalibrationParameter.DacHigh);
                ushort addrDacLow = ResolveAddress(request, CalibrationParameter.DacLow);
                ushort addrXndHigh = ResolveAddress(request, CalibrationParameter.XndHigh);
                ushort addrXndLow = ResolveAddress(request, CalibrationParameter.XndLow);

                if (addrDacHigh == 0 || addrXndHigh == 0)
                {
                    result.Success = false;
                    result.Message = $"地址解析失败: 通道={request.Channel}, 频点={request.FrequencyIndex}, 模式={request.Mode}";
                    LogMessage?.Invoke(result.Message);
                    return result;
                }

                LogMessage?.Invoke(
                    $"EEPROM地址: DAChigh=0x{addrDacHigh:X4}, DAClow={(addrDacLow == 0 ? "无" : "0x" + addrDacLow.ToString("X4"))}, " +
                    $"XNDhigh=0x{addrXndHigh:X4}, XNDlow=0x{addrXndLow:X4}");

                double frequencyMHz = _calibrationLogic.GetFrequencyValue(request.FrequencyIndex);
                try
                {
                    _znb8.SetMarkerFrequency(frequencyMHz);
                    LogMessage?.Invoke($"矢网仪 marker 已定位到 {frequencyMHz:F0} MHz");
                }
                catch (Exception ex)
                {
                    LogMessage?.Invoke($"设置 marker 频率失败({ex.Message})，沿用当前 marker 位置");
                }

                byte dacHigh = await ReadRegisterAsync(addrDacHigh, request.InitialDacHigh, token);
                byte dacLow = await ReadRegisterAsync(addrDacLow, request.InitialDacLow, token);
                byte xndHigh = await ReadRegisterAsync(addrXndHigh, request.InitialXndHigh, token);
                byte xndLow = await ReadRegisterAsync(addrXndLow, request.InitialXndLow, token);

                LogMessage?.Invoke(
                    $"初值: DAC=0x{dacHigh:X2}{dacLow:X2}, XND=0x{xndHigh:X2}{xndLow:X2}");

                ProgressChanged?.Invoke(1, 3);
                var amplitudeResult = await CalibrateQuantityAsync(
                    "幅度", CalibrationParameter.DacHigh, CalibrationParameter.DacLow,
                    dacHigh, dacLow, request.TargetAmplitude, GetThreshold(request),
                    request.AdjustDacLow && addrDacLow != 0, isAmplitude: true, token);

                result.Iterations += amplitudeResult.Iterations;
                result.FinalAmplitude = amplitudeResult.FinalValue;
                result.DacHigh = amplitudeResult.FinalHigh;
                result.DacLow = amplitudeResult.FinalLow;

                if (!amplitudeResult.Success)
                {
                    result.Success = false;
                    result.Message = amplitudeResult.Message;
                    result.Cancelled = amplitudeResult.Cancelled;
                    return result;
                }

                ProgressChanged?.Invoke(2, 3);
                var phaseResult = await CalibrateQuantityAsync(
                    "相位", CalibrationParameter.XndHigh, CalibrationParameter.XndLow,
                    xndHigh, xndLow, request.TargetPhase, GetThreshold(request),
                    adjustLow: true, isAmplitude: false, token);

                result.Iterations += phaseResult.Iterations;
                result.FinalPhase = phaseResult.FinalValue;
                result.XndHigh = phaseResult.FinalHigh;
                result.XndLow = phaseResult.FinalLow;

                if (!phaseResult.Success)
                {
                    result.Success = false;
                    result.Message = phaseResult.Message;
                    result.Cancelled = phaseResult.Cancelled;
                    return result;
                }

                ProgressChanged?.Invoke(3, 3);
                double finalAmplitude = await ReadAmplitudeAsync(token);
                double finalPhase = await ReadPhaseAsync(token);

                result.FinalAmplitude = finalAmplitude;
                result.FinalPhase = finalPhase;

                double amplitudeError = Math.Abs(finalAmplitude - request.TargetAmplitude);
                double phaseError = Math.Abs(finalPhase - request.TargetPhase);
                bool amplitudeOk = amplitudeError <= GetThreshold(request);
                bool phaseOk = phaseError <= GetThreshold(request);

                LogMessage?.Invoke(
                    $"终检: 幅度={finalAmplitude:F3}(误差{amplitudeError:F3}), 相位={finalPhase:F3}(误差{phaseError:F3})");

                result.Success = amplitudeOk && phaseOk;
                result.Message = result.Success
                    ? "校准完成"
                    : $"终检未达标: {(amplitudeOk ? "" : $"幅度误差{amplitudeError:F3}; ")}{(phaseOk ? "" : $"相位误差{phaseError:F3}; ")}";

                LogMessage?.Invoke(result.Message);
            }
            catch (OperationCanceledException)
            {
                result.Success = false;
                result.Cancelled = true;
                result.Message = "校准已取消";
                LogMessage?.Invoke(result.Message);
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.Message = $"校准异常: {ex.Message}";
                LogMessage?.Invoke(result.Message);
            }
            finally
            {
                _cts?.Dispose();
                _cts = null;
            }

            return result;
        }

        /// <summary>
        /// 单个校准量的迭代结果
        /// </summary>
        private class QuantityResult
        {
            /// <summary>是否成功</summary>
            public bool Success { get; set; }
            /// <summary>结果消息</summary>
            public string Message { get; set; } = "";
            /// <summary>是否被取消</summary>
            public bool Cancelled { get; set; }
            /// <summary>迭代次数</summary>
            public int Iterations { get; set; }
            /// <summary>最终测量值</summary>
            public double FinalValue { get; set; }
            /// <summary>最终高字节</summary>
            public byte FinalHigh { get; set; }
            /// <summary>最终低字节</summary>
            public byte FinalLow { get; set; }
        }

        /// <summary>
        /// 通用校准迭代：幅度与相位共用
        /// 算法要点：
        ///   1. 首次迭代用高字节 +1 试探，测量反馈确定调节方向
        ///   2. 步长 = |error| × 2，大误差上限 30（相位 20），小误差上限 10
        ///   3. 大误差同时调整高低字节快速逼近，小误差只调低字节精调以降低扰动
        ///   4. 每次写入后软复位使 EEPROM 值生效，再等待稳定后重新测量
        /// </summary>
        private async Task<QuantityResult> CalibrateQuantityAsync(
            string name,
            CalibrationParameter highParam,
            CalibrationParameter lowParam,
            byte initialHigh,
            byte initialLow,
            double target,
            double threshold,
            bool adjustLow,
            bool isAmplitude,
            CancellationToken token)
        {
            var result = new QuantityResult();

            LogMessage?.Invoke($"开始{name}校准, 目标={target:F3}, 阈值={threshold:F3}");

            byte high = initialHigh;
            byte low = initialLow;

            // 调节方向：1 = 增大参数会使测量值增大，-1 = 增大参数会使测量值减小，0 = 未确定
            int direction = 0;
            bool directionProbed = false;

            double currentValue = isAmplitude
                ? await ReadAmplitudeAsync(token)
                : await ReadPhaseAsync(token);

            LogMessage?.Invoke($"初始{name}值: {currentValue:F3}");

            for (int i = 0; i < MaxIterations; i++)
            {
                token.ThrowIfCancellationRequested();

                double error = currentValue - target;
                double absError = Math.Abs(error);

                if (absError <= threshold)
                {
                    result.Success = true;
                    result.Message = $"{name}收敛";
                    result.Iterations = i;
                    result.FinalValue = currentValue;
                    result.FinalHigh = high;
                    result.FinalLow = low;
                    LogMessage?.Invoke(
                        $"{name}校准完成: 目标={target:F3}, 实际={currentValue:F3}, 迭代={i}, " +
                        $"参数=0x{high:X2}{low:X2}");
                    return result;
                }

                // 首次迭代：探测调节方向
                if (!directionProbed)
                {
                    direction = await ProbeDirectionAsync(
                        highParam, lowParam, high, low, adjustLow, isAmplitude, token);
                    directionProbed = true;

                    if (direction == 0)
                    {
                        // 探测失败（参数已到边界或无可写地址）：按"减小参数使测量值减小"的保守约定
                        direction = -1;
                        LogMessage?.Invoke($"{name}方向探测失败，采用默认方向：减小参数");
                    }
                    else
                    {
                        LogMessage?.Invoke(
                            $"{name}方向确定: 增大参数 -> 测量值{(direction > 0 ? "增大" : "减小")}");
                    }

                    // 探测过程已恢复原值，重新测量建立基准
                    currentValue = isAmplitude
                        ? await ReadAmplitudeAsync(token)
                        : await ReadPhaseAsync(token);
                    continue;
                }

                // 步长：按误差比例放大，小误差收敛到 [1,10]
                int step = CalculateStep(absError, isAmplitude);
                bool largeError = absError > LARGE_ERROR_THRESHOLD;

                // 误差为正表示测量值偏大，需要减小参数；误差为负表示偏小，需要增大参数
                bool needIncrease = error < 0;
                int delta = needIncrease ? step : -step;
                if (direction < 0)
                {
                    delta = -delta;
                }

                byte oldHigh = high;
                byte oldLow = low;

                if (adjustLow && largeError)
                {
                    // 大误差：高低字节同时调整，快速逼近
                    int newValue = Combine(high, low) + delta;
                    newValue = Math.Max(0, Math.Min(65535, newValue));
                    high = (byte)((newValue >> 8) & 0xFF);
                    low = (byte)(newValue & 0xFF);
                }
                else if (adjustLow)
                {
                    // 小误差：只调低字节，分辨率更高且对其他量扰动更小
                    low = ClampByte(low + delta);
                }
                else
                {
                    // 不允许调整低字节时，只能调高字节
                    high = ClampByte(high + delta);
                }

                // DAC 高字节按模式限幅（正常模式 0x0F，天线模式 0xFF）
                if (isAmplitude)
                {
                    byte maxHigh = _currentRequest?.Mode == "antenna" ? DacHighMaxAntenna : DacHighMaxNormal;
                    if (high > maxHigh)
                    {
                        LogMessage?.Invoke($"DAC 高字节 0x{high:X2} 超过模式上限 0x{maxHigh:X2}，已限幅");
                        high = maxHigh;
                    }
                    if (high < MinCalibrationValue)
                    {
                        high = MinCalibrationValue;
                    }
                }

                LogMessage?.Invoke(
                    $"{name}迭代 {i + 1}: 误差={error:F3}, 步长={step}, " +
                    $"参数 0x{oldHigh:X2}{oldLow:X2} -> 0x{high:X2}{low:X2}");

                if (!await WriteQuantityAsync(highParam, lowParam, high, low, adjustLow, token))
                {
                    result.Success = false;
                    result.Message = $"{name}EEPROM 写入失败";
                    result.Iterations = i + 1;
                    result.FinalValue = currentValue;
                    result.FinalHigh = high;
                    result.FinalLow = low;
                    return result;
                }

                // 直写 EEPROM 不会更新 MCU 校准缓存，必须软复位后才生效
                if (!await ApplyValuesAsync(token))
                {
                    result.Success = false;
                    result.Message = $"{name}校准值软复位失败，未生效";
                    result.Iterations = i + 1;
                    result.FinalValue = currentValue;
                    result.FinalHigh = high;
                    result.FinalLow = low;
                    return result;
                }

                await Task.Delay(IterationSettleDelayMs, token);

                currentValue = isAmplitude
                    ? await ReadAmplitudeAsync(token)
                    : await ReadPhaseAsync(token);
            }

            result.Success = false;
            result.Message = $"{name}迭代超限({MaxIterations}次)";
            result.Iterations = MaxIterations;
            result.FinalValue = currentValue;
            result.FinalHigh = high;
            result.FinalLow = low;
            return result;
        }

        /// <summary>
        /// 探测调节方向
        /// 将高字节 +1 写入并测量，比较测量值变化方向
        /// </summary>
        /// <returns>1 = 增大参数使测量值增大，-1 = 增大参数使测量值减小，0 = 探测失败</returns>
        private async Task<int> ProbeDirectionAsync(
            CalibrationParameter highParam,
            CalibrationParameter lowParam,
            byte high,
            byte low,
            bool adjustLow,
            bool isAmplitude,
            CancellationToken token)
        {
            ushort addrHigh = ResolveAddressByParam(highParam);
            ushort addrLow = ResolveAddressByParam(lowParam);

            if (addrHigh == 0)
            {
                return 0;
            }

            // 高字节已到上限时改为减小 1 字节试探；上限受模式约束
            byte highMax = 0xFF;
            if (isAmplitude)
            {
                highMax = _currentRequest?.Mode == "antenna" ? DacHighMaxAntenna : DacHighMaxNormal;
            }

            byte probeValue;
            bool probeIncreased;
            if (high < highMax)
            {
                probeValue = (byte)(high + 1);
                probeIncreased = true;
            }
            else if (high > MinCalibrationValue)
            {
                probeValue = (byte)(high - 1);
                probeIncreased = false;
            }
            else
            {
                LogMessage?.Invoke("方向探测失败：高字节已在边界，无法试探");
                return 0;
            }

            if (!await WriteRegisterAsync(addrHigh, probeValue, highParam.ToString(), token))
            {
                return 0;
            }

            if (!await ApplyValuesAsync(token))
            {
                return 0;
            }

            await Task.Delay(IterationSettleDelayMs, token);

            double probeValueMeasured = isAmplitude
                ? await ReadAmplitudeAsync(token)
                : await ReadPhaseAsync(token);

            // 恢复原值
            if (!await WriteRegisterAsync(addrHigh, high, highParam.ToString(), token) || !await ApplyValuesAsync(token))
            {
                return 0;
            }

            await Task.Delay(IterationSettleDelayMs, token);

            double baseValue = isAmplitude
                ? await ReadAmplitudeAsync(token)
                : await ReadPhaseAsync(token);

            double diff = probeValueMeasured - baseValue;

            if (Math.Abs(diff) < 1e-9)
            {
                LogMessage?.Invoke("方向探测：测量值无变化，判定为探测失败");
                return 0;
            }

            // 探测值增大时测量值增大 → 方向 +1；探测值减小时测量值减小 → 方向也是 +1
            int direction = diff > 0 ? 1 : -1;
            if (!probeIncreased)
            {
                direction = -direction;
            }

            LogMessage?.Invoke($"方向探测: 试探值测量={probeValueMeasured:F3}, 基准值测量={baseValue:F3}");
            return direction;
        }

        /// <summary>
        /// 写入一个校准量的高低字节
        /// </summary>
        private async Task<bool> WriteQuantityAsync(
            CalibrationParameter highParam,
            CalibrationParameter lowParam,
            byte high,
            byte low,
            bool adjustLow,
            CancellationToken token)
        {
            ushort addrHigh = ResolveAddressByParam(highParam);
            ushort addrLow = ResolveAddressByParam(lowParam);

            if (addrHigh == 0)
            {
                LogMessage?.Invoke("写入失败: 高字节地址无效");
                return false;
            }

            if (!await WriteRegisterAsync(addrHigh, high, highParam.ToString(), token))
            {
                return false;
            }

            if (adjustLow && addrLow != 0)
            {
                if (!await WriteRegisterAsync(addrLow, low, lowParam.ToString(), token))
                {
                    return false;
                }
            }

            // normal 模式同步写入 36dB 镜像地址，保持两个模式参数一致
            if (WriteDb36Mirror && _currentRequest?.Mode == "normal")
            {
                ushort db36High = ResolveDb36Address(highParam);
                if (db36High != 0)
                {
                    await WriteRegisterAsync(db36High, high, highParam.ToString() + "(36db)", token);
                }

                if (adjustLow && addrLow != 0)
                {
                    ushort db36Low = ResolveDb36Address(lowParam);
                    if (db36Low != 0)
                    {
                        await WriteRegisterAsync(db36Low, low, lowParam.ToString() + "(36db)", token);
                    }
                }
            }

            return true;
        }

        /// <summary>
        /// 写入单个寄存器字节并校验
        /// </summary>
        private async Task<bool> WriteRegisterAsync(ushort address, byte value, string paramName, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            bool success = await Task.Run(() => _tempSerialPort.WriteEEPROM(address, value));

            if (!success)
            {
                LogMessage?.Invoke($"写入{paramName}失败: 地址0x{address:X4}, 值0x{value:X2}");
                return false;
            }

            ParameterWritten?.Invoke(paramName, value);

            if (VerifyAfterWrite)
            {
                byte? readBack = await Task.Run(() => _tempSerialPort.ReadEEPROM(address));
                if (readBack.HasValue && readBack.Value != value)
                {
                    LogMessage?.Invoke($"写入{paramName}校验不一致: 地址0x{address:X4}, 写入0x{value:X2}, 读回0x{readBack.Value:X2}");
                    return false;
                }
                if (!readBack.HasValue)
                {
                    LogMessage?.Invoke($"写入{paramName}读回校验失败: 地址0x{address:X4} 无法读取");
                    return false;
                }
            }

            LogMessage?.Invoke($"写入{paramName}: 地址0x{address:X4}, 值0x{value:X2}");
            return true;
        }

        /// <summary>
        /// 软复位 MCU 使 EEPROM 中的校准值生效
        /// </summary>
        private async Task<bool> ApplyValuesAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            bool success = await Task.Run(() => _tempSerialPort.SoftReset());
            if (!success)
            {
                LogMessage?.Invoke("MCU 软复位失败");
                return false;
            }

            await Task.Delay(SoftResetDelayMs, token);
            return true;
        }

        /// <summary>
        /// 读取寄存器当前值，失败时回退到调用方给出的初值
        /// </summary>
        private async Task<byte> ReadRegisterAsync(ushort address, byte fallback, CancellationToken token)
        {
            if (address == 0)
            {
                return fallback;
            }

            token.ThrowIfCancellationRequested();

            byte? value = await Task.Run(() => _tempSerialPort.ReadEEPROM(address));
            return value ?? fallback;
        }

        /// <summary>
        /// 读取幅度值（迹线2 / Trc2）
        /// </summary>
        private async Task<double> ReadAmplitudeAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return await Task.Run(() =>
            {
                _znb8.SelectTrace2();
                return _znb8.ReadTrace2Mark();
            });
        }

        /// <summary>
        /// 读取相位值（迹线1 / Trc1）
        /// </summary>
        private async Task<double> ReadPhaseAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return await Task.Run(() =>
            {
                _znb8.SelectTrace1();
                return _znb8.ReadTrace1Mark();
            });
        }

        /// <summary>
        /// 计算步长：|error| × 2，大误差与小误差分档限幅
        /// </summary>
        private static int CalculateStep(double absError, bool isAmplitude)
        {
            int step = (int)(absError * 2);
            int maxStep = isAmplitude ? MAX_STEP_AMPLITUDE : MAX_STEP_PHASE;

            if (absError > LARGE_ERROR_THRESHOLD)
            {
                // 大误差：快速逼近
                return Math.Max(2, Math.Min(maxStep, step));
            }

            // 小误差：精调
            return Math.Max(MIN_STEP, Math.Min(MAX_SMALL_STEP, step));
        }

        /// <summary>
        /// 合并高低字节为 16 位值
        /// </summary>
        private static int Combine(byte high, byte low)
        {
            return (high << 8) | low;
        }

        /// <summary>
        /// 字节钳制到 0-255
        /// </summary>
        private static byte ClampByte(int value)
        {
            return (byte)Math.Max(0, Math.Min(255, value));
        }

        /// <summary>
        /// 解析指定参数在当前校准上下文中的 EEPROM 地址
        /// </summary>
        private ushort ResolveAddress(CalibrationRequest request, CalibrationParameter parameter)
        {
            return _addressResolver.GetAddress(
                parameter, request.FrequencyIndex, request.TemperatureIndex, request.Channel, request.Mode);
        }

        /// <summary>
        /// 解析指定参数的 36dB 镜像地址
        /// </summary>
        private ushort ResolveDb36Address(CalibrationParameter parameter)
        {
            if (_currentRequest == null)
            {
                return 0;
            }

            return _addressResolver.GetAddress(
                parameter, _currentRequest.FrequencyIndex, _currentRequest.TemperatureIndex,
                _currentRequest.Channel, _currentRequest.Mode, useDb36: true);
        }

        /// <summary>
        /// 解析参数地址（依赖当前请求上下文）
        /// </summary>
        private ushort ResolveAddressByParam(CalibrationParameter parameter)
        {
            if (_currentRequest == null)
            {
                return 0;
            }

            return ResolveAddress(_currentRequest, parameter);
        }

        /// <summary>
        /// 校验校准请求参数
        /// </summary>
        private bool ValidateRequest(CalibrationRequest request, out string error)
        {
            error = "";

            int maxChannel = _channelMode == "CH8" ? 8 : 5;
            if (request.Channel < 1 || request.Channel > maxChannel)
            {
                error = $"通道号超出范围 (1-{maxChannel}): {request.Channel}";
                return false;
            }

            if (request.FrequencyIndex < 1 || request.FrequencyIndex > 4)
            {
                error = $"频点索引超出范围 (1-4): {request.FrequencyIndex}";
                return false;
            }

            if (request.TemperatureIndex < 1 || request.TemperatureIndex > 31)
            {
                error = $"温度索引超出范围 (1-31): {request.TemperatureIndex}";
                return false;
            }

            if (request.Mode != "normal" && request.Mode != "antenna")
            {
                error = $"未知校准模式: {request.Mode}";
                return false;
            }

            return true;
        }

        /// <summary>
        /// 获取本次校准使用的误差阈值
        /// </summary>
        private double GetThreshold(CalibrationRequest request)
        {
            if (request.ErrorThreshold > 0)
            {
                return request.ErrorThreshold;
            }

            return Math.Max(AmplitudeTolerance, PhaseTolerance);
        }
    }
}
