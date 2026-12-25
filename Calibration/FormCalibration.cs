using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using 五通道自动测试.Instruments;
using 五通道自动测试.Services;
using 五通道自动测试.Test;
using TemperatureChamber;
using TemperatureChamber.Models;

namespace 五通道自动测试.Calibration
{
    /// <summary>
    /// 五通道自动测试系统的校准窗体
    /// 提供温度传感器连接、通道选择、频率选择和校准参数配置功能
    /// 支持常温测试和温度相关的校准地址计算
    /// </summary>
    public partial class FormCalibration : Form
    {
        #region 成员变量
        
        // 仪器和服务相关
        private readonly InstrumentManager _instrumentManager;
        private Form1? _mainForm;
        private VerificationService? _verificationService;
        
        // 状态变量
        private int _currentChannel = 1;
        private int _frequencyIndex = 1;
        private int _temperatureIndex = 1;
        private bool _isUlw2Mode = false;
        private bool _isPowerOn = false; // 电源状态
        private float _currentTemperature = 0;
        private string _currentMode = "normal"; // 当前模式：normal 或 antenna
        private string _channelMode = "CH5"; // 当前通道模式：CH5 或 CH8
        private bool _isOperationInProgress = false; // 操作进行中标志，用于阻止滚轮切换频点
        
        // 保存write2和read2按钮的原始状态，用于恢复
        private bool _write2WasEnabled = true;
        private bool _read2WasEnabled = true;
        
        // 验证测试结果
        private List<TestResult> _verificationResults = new List<TestResult>();
        
        // 温度相关
        private readonly TemperatureSerialPortManager _temperatureSerialPortManager;
        private bool _autoUpdateTemp = false;
        
        // 校准逻辑和UI更新器
        private readonly CalibrationLogic _calibrationLogic;
        private readonly CalibrationUIUpdater _calibrationUIUpdater;
        private readonly CalibrationAddressCalculator8 _addressCalculator8;

        // 长按连续变化相关
        private readonly System.Windows.Forms.Timer _initialDelayTimer;
        private readonly System.Windows.Forms.Timer _repeatTimer;
        private TextBox? _targetTextBox;
        private int _repeatDirection;

        // 温箱控制相关
        private ChamberController? _chamberController;
        private ChamberConfig? _chamberConfig;
        private TemperaturePhaseVerificationService? _tempPhaseService;
        private bool _isTempPhaseRunning = false;

        public ChamberController? ChamberController => _chamberController;
        public float CurrentTemperature => _currentTemperature;

        #endregion

        /// <summary>
        /// 构造函数，初始化校准窗体
        /// 1. 接收仪器管理器和主窗体引用
        /// 2. 调用InitializeComponent加载UI布局
        /// 3. 初始化频率按钮、通道选择、温度下拉框等控件
        /// 4. 绑定窗体关闭事件
        /// 5. 计算并更新校准参数显示
        /// </summary>
        /// <param name="instrumentManager">仪器管理器实例，用于控制频谱仪和信号源</param>
        /// <param name="mainForm">主窗体引用（可选）</param>
        public FormCalibration(InstrumentManager instrumentManager, Form1? mainForm = null)
        {
            // 接收外部传入的仪器管理器和主窗体
            _instrumentManager = instrumentManager;
            _mainForm = mainForm;

            // 调用Windows Forms设计器生成的代码，初始化UI控件
            InitializeComponent();

            // 设置温度序列默认选择 Sequence3（验证相位一致性）
            if (cmbSequencePreset != null)
            {
                cmbSequencePreset.SelectedIndex = 1;
            }

            MaximizeBox = false;
            FormBorderStyle = FormBorderStyle.FixedSingle;

            // 初始化校准逻辑
            _calibrationLogic = new CalibrationLogic();

            // 初始化八通道地址计算器
            _addressCalculator8 = new CalibrationAddressCalculator8();

            // 初始化温度串口管理器
            _temperatureSerialPortManager = new TemperatureSerialPortManager(
                OnTemperatureUpdated,
                OnLogMessage,
                OnEepromDataReceived);

            // 初始化校准UI更新器
            _calibrationUIUpdater = new CalibrationUIUpdater(
                this,
                LogMessage,
                _calibrationLogic,
                _addressCalculator8);

            // 初始化长按连续变化的 Timer
            _initialDelayTimer = new System.Windows.Forms.Timer();
            _initialDelayTimer.Interval = 300;
            _initialDelayTimer.Tick += OnInitialDelayTimerTick;

            _repeatTimer = new System.Windows.Forms.Timer();
            _repeatTimer.Interval = 50;
            _repeatTimer.Tick += OnRepeatTimerTick;

            // 初始化验证服务
            _verificationService = new VerificationService(
                _instrumentManager,
                this,
                AddCalibrationResult,
                LogMessage,
                _channelMode);

            // 初始化各功能模块
            InitializeFrequencyButtons();    // 频率选择按钮 (3.33GHz/3.35GHz/3.37GHz/3.39GHz)
            InitializeChannelSelection();    // 通道选择复选框 (通道1-通道5)
            InitializeCalibrationUI();       // 初始化校准UI控件
            InitializeControls();            // 其他控件事件绑定

            // 订阅电源状态变化事件
            _instrumentManager.PowerStateChanged += OnPowerStateChanged;

            // 初始化校准结果表格（先初始化列，再添加行）
            InitializeCalibrationResultsGrid();

            // 订阅窗体关闭事件，确保资源被正确释放
            this.FormClosing += FormCalibration_FormClosing;

            // 初始化模式状态
            _calibrationUIUpdater.SetCurrentMode(_currentMode);
            
            // 初始化通道模式选择控件
            modechance.SelectedIndex = 0; // 默认选择CH5
            // 手动触发一次事件，初始化通道状态
            ModeChance_SelectedIndexChanged(modechance, EventArgs.Empty);
            
            // 根据当前频率和温度设置计算校准地址
            CalculateAddresses();

            // 更新UI控件显示当前通道的校准参数地址
            UpdateCalibrationControls();

            // 进入校准界面时，默认向信号源和工装板发送3330MHz频率
            double defaultFrequency = 3330.0;

            try
            {
                // 向工装板发送3330MHz频率切换命令
                _instrumentManager.SendFrequencyCommand(defaultFrequency);

                // 向信号源发送3330MHz频率切换命令
                _instrumentManager.SignalGenerator.SetFrequency(defaultFrequency);

                // 根据当前选中的通道向工装板发送通道切换命令
                int currentChannel = GetCurrentSelectedChannel();
                _instrumentManager.SwitchChannel(currentChannel);

                LogMessage($"初始化完成：频率设置为 {defaultFrequency} MHz，通道设置为 {currentChannel}");
            }
            catch (Exception ex)
            {
                string errorMsg = $"初始化失败：{ex.Message}";
                LogMessage(errorMsg);
                MessageBox.Show(errorMsg, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }

            InitializeChamberController();
            InitializeTempPhaseControls();
        }

        private void InitializeChamberController()
        {
            if (_mainForm is Form1 mainForm && mainForm.ChamberControlForm != null && 
                !mainForm.ChamberControlForm.IsDisposed && 
                mainForm.ChamberControlForm.ChamberController?.IsConnected == true)
            {
                _chamberController = mainForm.ChamberControlForm.ChamberController;
                LogMessage("已使用温箱控制界面共享的温箱连接");
            }
            else
            {
                _chamberConfig = new ChamberConfig
                {
                    PortName = GetChamberPortFromConfig(),
                    BaudRate = 38400,
                    DataBits = 8,
                    Parity = System.IO.Ports.Parity.Even,
                    StopBits = System.IO.Ports.StopBits.One,
                    SlaveId = 1,
                    Timeout = 10000,
                    MinTemperature = -58,
                    MaxTemperature = 150
                };

                _chamberController = new ChamberController(_chamberConfig);
            }

            _tempPhaseService = new TemperaturePhaseVerificationService(
                _instrumentManager,
                _chamberController,
                this,
                () => (double)_currentTemperature,
                LogMessage,
                UpdateTempPhaseProgress,
                OnTempPhasePowerStateChanged,
                AddCalibrationResult,
                _channelMode);
        }

        private string GetChamberPortFromConfig()
        {
            if (_mainForm?.InstrumentConfig?.SerialPorts?.Chamber != null &&
                !string.IsNullOrEmpty(_mainForm.InstrumentConfig.SerialPorts.Chamber.PortName))
            {
                return _mainForm.InstrumentConfig.SerialPorts.Chamber.PortName;
            }
            return "COM4";
        }

        private string GetTemperatureSensorPortFromConfig()
        {
            if (_mainForm?.InstrumentConfig?.SerialPorts?.TemperatureSensor != null &&
                !string.IsNullOrEmpty(_mainForm.InstrumentConfig.SerialPorts.TemperatureSensor.PortName))
            {
                return _mainForm.InstrumentConfig.SerialPorts.TemperatureSensor.PortName;
            }
            return "COM9";
        }

        private void InitializeTempPhaseControls()
        {
            if (cmbSequencePreset != null)
            {
                cmbSequencePreset.SelectedIndexChanged += CmbSequencePreset_SelectedIndexChanged;
            }

            if (btnStartTempPhase != null)
            {
                btnStartTempPhase.Click += BtnStartTempPhase_Click;
            }

            if (btnHoldTempPhase != null)
            {
                btnHoldTempPhase.Click += Hold_Click;
            }

            if (skip != null)
            {
                skip.Click += Skip_Click;
            }
        }

        private void CmbSequencePreset_SelectedIndexChanged(object? sender, EventArgs e)
        {
            if (cmbSequencePreset != null && txtCustomSequence != null)
            {
                txtCustomSequence.Visible = cmbSequencePreset.SelectedIndex == 2;
            }
        }

        private async void BtnStartTempPhase_Click(object? sender, EventArgs e)
        {
            if (_isTempPhaseRunning)
            {
                _tempPhaseService?.Stop();
                LogMessage("正在停止验证...");
                return;
            }

            if (_chamberController == null)
            {
                MessageBox.Show("温箱控制器未初始化", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            try
            {
                if (_mainForm is Form1 mainForm && mainForm.ChamberControlForm != null &&
                    !mainForm.ChamberControlForm.IsDisposed &&
                    mainForm.ChamberControlForm.ChamberController?.IsConnected == true)
                {
                    _chamberController = mainForm.ChamberControlForm.ChamberController;
                    LogMessage("已使用温箱控制界面共享的温箱连接");
                }

                if (!_chamberController.IsConnected)
                {
                    MessageBox.Show("请先在温箱控制界面连接温箱设备", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                double[] sequence = GetSelectedSequence();
                if (sequence == null || sequence.Length == 0)
                {
                    MessageBox.Show("请选择或输入温度序列", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                _isTempPhaseRunning = true;
                btnStartTempPhase.Text = "停止";
                btnHoldTempPhase.Enabled = true;
                cmbSequencePreset.Enabled = false;

                _isUlw2Mode = true;
                ultraWork2.BackColor = Color.FromArgb(255, 240, 240);
                LogMessage("已自动进入ulw2模式");

                if (_tempPhaseService != null)
                {
                    _tempPhaseService.ChannelMode = _channelMode;
                    _tempPhaseService.OnTemperatureStable = ExecuteVerificationTestAsync;
                    LogMessage($"当前通道模式: {_channelMode}");
                }

                _verificationResults.Clear();
                if (dgvCalibrationResults != null)
                {
                    dgvCalibrationResults.Rows.Clear();
                }

                await _tempPhaseService!.RunVerificationAsync(sequence);

                LogMessage("温度相位一致性验证完成");

                if (_isUlw2Mode && _verificationResults.Count > 0)
                {
                    LogMessage("ulw2模式：开始自动导出验证结果...");
                    ExportVerificationResults();
                }
            }
            catch (Exception ex)
            {
                LogMessage($"验证过程发生错误: {ex.Message}");
                MessageBox.Show($"验证过程发生错误: {ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                _isTempPhaseRunning = false;
                btnStartTempPhase.Text = "开始";
                btnHoldTempPhase.Enabled = false;
                btnHoldTempPhase.Text = "保持";
                cmbSequencePreset.Enabled = true;
            }
        }

        private void Skip_Click(object? sender, EventArgs e)
        {
            _tempPhaseService?.SkipCurrentStep();
            LogMessage("已发送跳过当前温度点命令");
        }

        private void Hold_Click(object? sender, EventArgs e)
        {
            _tempPhaseService?.ToggleHold();
            if (_tempPhaseService?.IsHold == true)
            {
                btnHoldTempPhase.Text = "继续";
            }
            else
            {
                btnHoldTempPhase.Text = "保持";
            }
        }

        private double[]? GetSelectedSequence()
        {
            if (cmbSequencePreset == null || txtCustomSequence == null)
                return null;

            switch (cmbSequencePreset.SelectedIndex)
            {
                case 0:
                    return TemperaturePhaseVerificationService.GetSequence1();
                case 1:
                    return TemperaturePhaseVerificationService.GetSequence3();
                case 2:
                    string input = txtCustomSequence.Text.Trim();
                    if (string.IsNullOrEmpty(input))
                    {
                        MessageBox.Show("请输入自定义温度序列", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return null;
                    }

                    try
                    {
                        var temps = input.Split(',')
                            .Select(s => double.Parse(s.Trim()))
                            .ToArray();
                        return temps;
                    }
                    catch
                    {
                        MessageBox.Show("输入格式不正确，请使用逗号分隔的温度值，如：35,-25,-52", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return null;
                    }
                default:
                    return null;
            }
        }

        private void UpdateTempPhaseProgress(int current, int total, double moduleTemp, double chamberTemp)
        {
            if (InvokeRequired)
            {
                Invoke(new Action(() => UpdateTempPhaseProgress(current, total, moduleTemp, chamberTemp)));
                return;
            }

            if (lblProgress != null)
            {
                lblProgress.Text = $"进度: {current}/{total}";
            }

            if (lblChamberTemp != null)
            {
                lblChamberTemp.Text = $"温箱设定: {chamberTemp:F1}℃ | 模块目标: {moduleTemp:F1}℃";
            }
        }

        private void OnTempPhasePowerStateChanged(bool isOn)
        {
            if (InvokeRequired)
            {
                Invoke(new Action(() => OnTempPhasePowerStateChanged(isOn)));
                return;
            }

            if (SwitchPower != null)
            {
                if (isOn)
                {
                    SwitchPower.BackColor = Color.LightCoral;
                    SwitchPower.Text = "关闭供电";
                }
                else
                {
                    SwitchPower.BackColor = Color.LightGreen;
                    SwitchPower.Text = "开启供电";
                }
            }
        }

        /// <summary>
        /// 初始化校准结果表格
        /// 设置表格列和样式，仅显示测试项和测试值两列
        /// </summary>
        private void InitializeCalibrationResultsGrid()
        {
            // 添加空引用检查
            if (dgvCalibrationResults == null) return;

            // 清空现有列（如果有）
            dgvCalibrationResults.Columns.Clear();

            // 添加测试项列
            dgvCalibrationResults.Columns.Add("TestItem", "测试项");

            // 添加测试值列
            dgvCalibrationResults.Columns.Add("Value", "测试值");

            // 设置列宽自动调整
            dgvCalibrationResults.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;

            // 设置列比例
            dgvCalibrationResults.Columns["TestItem"].FillWeight = 180;
            dgvCalibrationResults.Columns["Value"].FillWeight = 105;

            // 设置整列居中对齐
            foreach (DataGridViewColumn col in dgvCalibrationResults.Columns)
            {
                col.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            }

            // 设置列头居中对齐
            dgvCalibrationResults.ColumnHeadersDefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
        }

        /// <summary>
        /// 添加校准结果到表格
        /// </summary>
        /// <param name="testItem">测试项名称</param>
        /// <param name="value">测试值</param>
        private void AddCalibrationResult(string testItem, string value)
        {
            // 确保在UI线程中更新DataGridView控件
            if (this.InvokeRequired)
            {
                this.Invoke(new Action<string, string>(AddCalibrationResult), testItem, value);
                return;
            }

            // 添加空引用检查
            if (dgvCalibrationResults == null) return;

            // 检查是否有列，避免尝试向没有列的DataGridView添加行
            if (dgvCalibrationResults.Columns.Count == 0) return;

            dgvCalibrationResults.Rows.Add(testItem, value);

            // 自动滚动到最新行
            dgvCalibrationResults.FirstDisplayedScrollingRowIndex = dgvCalibrationResults.RowCount - 1;

            // 创建TestResult对象并存入列表
            try
            {
                // 从testItem中解析通道号和频率
                // 格式: "通道{channel} {frequency}MHz"
                var match = System.Text.RegularExpressions.Regex.Match(testItem, @"通道(CH5|CH8) (\d+)MHz");
                if (match.Success)
                {
                    string channelStr = match.Groups[1].Value;
                    int channel = channelStr == "CH5" ? 5 : 8;
                    double frequency = double.Parse(match.Groups[2].Value);
                    
                    // 尝试解析值
                    double testValue = 0;
                    if (double.TryParse(value, out testValue))
                    {
                        var result = new TestResult
                        {
                            Channel = channel,
                            TestItem = testItem,
                            Value = testValue,
                            Unit = "dBm",
                            IsPass = true, // 默认认为通过
                            TestTime = DateTime.Now,
                            StandardValue = 0,
                            ComparisonType = ""
                        };
                        _verificationResults.Add(result);
                    }
                }
            }
            catch (Exception ex)
            {
                LogMessage($"创建测试结果对象失败: {ex.Message}");
            }
        }
        /// <summary>
        /// 初始化通道选择控件
        /// 绑定通道选择事件到通用处理方法
        /// </summary>
        private void InitializeChannelSelection()
        {
            jzchannel1.Checked = true;
            jzchannel1.CheckedChanged += Channel_CheckedChanged;
            jzchannel2.CheckedChanged += Channel_CheckedChanged;
            jzchannel3.CheckedChanged += Channel_CheckedChanged;
            jzchannel4.CheckedChanged += Channel_CheckedChanged;
            jzchannel5.CheckedChanged += Channel_CheckedChanged;
            jzchannel6.CheckedChanged += Channel_CheckedChanged;
            jzchannel7.CheckedChanged += Channel_CheckedChanged;
            jzchannel8.CheckedChanged += Channel_CheckedChanged;
        }

        /// <summary>
        /// 获取当前选中的通道号
        /// </summary>
        /// <returns>当前选中的通道号（1-5）</returns>
        private int GetCurrentSelectedChannel()
        {
            if (jzchannel1.Checked) return 1;
            if (jzchannel2.Checked) return 2;
            if (jzchannel3.Checked) return 3;
            if (jzchannel4.Checked) return 4;
            if (jzchannel5.Checked) return 5;
            if (jzchannel6.Checked) return 6;
            if (jzchannel7.Checked) return 7;
            if (jzchannel8.Checked) return 8;
            return 1; // 默认返回1通道
        }

        /// <summary>
        /// 获取天线模式下的通道锁定代码
        /// </summary>
        /// <param name="channel">UI通道号(1-8)</param>
        /// <param name="channelMode">通道模式(CH5或CH8)</param>
        /// <returns>锁定代码(1-7)，0表示无需锁定</returns>
        private int GetChannelLockCode(int channel, string channelMode)
        {
            if (channelMode == "CH5")
            {
                switch (channel)
                {
                    case 1: return 1;  // A
                    case 2: return 2;  // B
                    case 4: return 3;  // D
                    case 5: return 4;  // E
                    default: return 0; // 无效通道
                }
            }
            else // CH8
            {
                switch (channel)
                {
                    case 1: return 1;  // A
                    case 2: return 2;  // B
                    case 3: return 3;  // C
                    case 5: return 4;  // E
                    case 6: return 5;  // F
                    case 7: return 6;  // G
                    case 8: return 7;  // H
                    default: return 0; // 无效通道
                }
            }
        }

        /// <summary>
        /// 初始化校准UI控件
        /// </summary>
        private void InitializeCalibrationUI()
        {
            // 初始化校准UI更新器的控件引用
            _calibrationUIUpdater.InitializeControls(
                txtCalDacHigh,
                txtCalDacLow,
                txtCalXndHigh,
                txtCalXndLow,
                lblAddrDacHigh,
                lblAddrDacLow,
                lblAddrXndHigh,
                lblAddrXndLow,
                comboBoxtemp,
                labeltemp,
                btnUpDacLow,
                btnDownDacLow,
                lblDacLow,
                read2,
                write2,
                txtCalXtalHigh,
                txtCalXtalLow,
                lblAddrXtalHigh,
                lblAddrXtalLow);

            // 绑定温度范围下拉框选择事件
            comboBoxtemp.SelectedIndexChanged += comboBoxtemp_SelectedIndexChanged;
        }

        /// <summary>
        /// 初始化控件事件绑定
        /// </summary>
        private void InitializeControls()
        {
            // 绑定打开/关闭温度传感器按钮事件
            openTempSerialPort.Click += openTempSerialPort_Click;

            // A208适配：绑定获取温度按钮事件（主动发送0x10读状态命令）
            getTemp.Click += getTemp_Click;

            // 绑定全部读取按钮事件
            AllRead.Click += AllRead_Click;

            // 绑定全表读取按钮事件
            btnFullTableRead.Click += btnFullTableRead_Click;

            // 绑定自动更新复选框事件
            checkBoxAuto.CheckedChanged += checkBoxAuto_CheckedChanged;

            // 绑定写按钮事件
            write1.Click += write1_Click;
            write2.Click += write2_Click;
            write3.Click += write3_Click;
            write4.Click += write4_Click;
            write5.Click += write5_Click;
            write6.Click += write6_Click;

            // 绑定模式选择控件事件
            normal.CheckedChanged += Mode_CheckedChanged;
            antenna.CheckedChanged += Mode_CheckedChanged;

            // 绑定模式选择下拉框事件
            modechance.SelectedIndexChanged += ModeChance_SelectedIndexChanged;

            // A208适配：只有正常模式，禁用天线模式切换
            antenna.Enabled = false;

            // A208适配：恒为五通道，禁用CH5/CH8切换
            modechance.Enabled = false;

            // 设置normal控件默认选中状态
            normal.Checked = true;

            // 初始化温度串口下拉菜单
            TempSerialPort.Items.AddRange(SerialPort.GetPortNames());
            string tempSensorPort = GetTemperatureSensorPortFromConfig();
            int targetPortIndex = TempSerialPort.Items.IndexOf(tempSensorPort);
            if (targetPortIndex >= 0)
            {
                TempSerialPort.SelectedIndex = targetPortIndex;
            }
            else if (TempSerialPort.Items.Count > 0)
            {
                TempSerialPort.SelectedIndex = 0;
            }

            // 初始化SwitchPower按钮
            SwitchPower.BackColor = Color.LightGreen;
            SwitchPower.Text = "开启供电";
            SwitchPower.FlatStyle = FlatStyle.Flat;
            SwitchPower.FlatAppearance.BorderSize = 0;
            SwitchPower.Click += SwitchPower_Click;

            // 绑定自动校准按钮事件
            btnAutoCalibration.Click += btnAutoCalibration_Click;

            // 绑定ulw1按钮事件
            ultraWork.Click += ultraWork1_Click;

            // 绑定DAC High上下箭头按钮的长按事件
            btnUpDacHigh.MouseDown += (s, e) => StartLongPress(txtCalDacHigh, 1);
            btnUpDacHigh.MouseUp += (s, e) => StopLongPress();
            btnUpDacHigh.MouseLeave += (s, e) => StopLongPress();
            btnDownDacHigh.MouseDown += (s, e) => StartLongPress(txtCalDacHigh, -1);
            btnDownDacHigh.MouseUp += (s, e) => StopLongPress();
            btnDownDacHigh.MouseLeave += (s, e) => StopLongPress();

            // 绑定DAC Low上下箭头按钮的长按事件
            btnUpDacLow.MouseDown += (s, e) => StartLongPress(txtCalDacLow, 16);
            btnUpDacLow.MouseUp += (s, e) => StopLongPress();
            btnUpDacLow.MouseLeave += (s, e) => StopLongPress();
            btnDownDacLow.MouseDown += (s, e) => StartLongPress(txtCalDacLow, -16);
            btnDownDacLow.MouseUp += (s, e) => StopLongPress();
            btnDownDacLow.MouseLeave += (s, e) => StopLongPress();

            // 绑定XND High上下箭头按钮的长按事件
            btnUpXndHigh.MouseDown += (s, e) => StartLongPress(txtCalXndHigh, 1);
            btnUpXndHigh.MouseUp += (s, e) => StopLongPress();
            btnUpXndHigh.MouseLeave += (s, e) => StopLongPress();
            btnDownXndHigh.MouseDown += (s, e) => StartLongPress(txtCalXndHigh, -1);
            btnDownXndHigh.MouseUp += (s, e) => StopLongPress();
            btnDownXndHigh.MouseLeave += (s, e) => StopLongPress();

            // 绑定XND Low上下箭头按钮的长按事件
            btnUpXndLow.MouseDown += (s, e) => StartLongPress(txtCalXndLow, 1);
            btnUpXndLow.MouseUp += (s, e) => StopLongPress();
            btnUpXndLow.MouseLeave += (s, e) => StopLongPress();
            btnDownXndLow.MouseDown += (s, e) => StartLongPress(txtCalXndLow, -1);
            btnDownXndLow.MouseUp += (s, e) => StopLongPress();
            btnDownXndLow.MouseLeave += (s, e) => StopLongPress();

            // 绑定晶振 High上下箭头按钮的长按事件
            btnUpXtalHigh.MouseDown += (s, e) => StartLongPress(txtCalXtalHigh, 1);
            btnUpXtalHigh.MouseUp += (s, e) => StopLongPress();
            btnUpXtalHigh.MouseLeave += (s, e) => StopLongPress();
            btnDownXtalHigh.MouseDown += (s, e) => StartLongPress(txtCalXtalHigh, -1);
            btnDownXtalHigh.MouseUp += (s, e) => StopLongPress();
            btnDownXtalHigh.MouseLeave += (s, e) => StopLongPress();

            // 绑定晶振 Low上下箭头按钮的长按事件
            btnUpXtalLow.MouseDown += (s, e) => StartLongPress(txtCalXtalLow, 1);
            btnUpXtalLow.MouseUp += (s, e) => StopLongPress();
            btnUpXtalLow.MouseLeave += (s, e) => StopLongPress();
            btnDownXtalLow.MouseDown += (s, e) => StartLongPress(txtCalXtalLow, -1);
            btnDownXtalLow.MouseUp += (s, e) => StopLongPress();
            btnDownXtalLow.MouseLeave += (s, e) => StopLongPress();

            // 绑定inLoss文本框事件
            inLoss.TextChanged += inLoss_TextChanged;

            // 绑定窗体滚轮事件，用于切换频率
            this.MouseWheel += FormCalibration_MouseWheel;
        }

        /// <summary>
        /// 滚轮事件处理方法 - 通过鼠标滚轮切换频点
        /// 滚轮向下滚动切换到下一个频点，滚轮向上滚动切换到上一个频点
        /// 仅当鼠标在窗体上时有效
        /// </summary>
        private void FormCalibration_MouseWheel(object sender, MouseEventArgs e)
        {
            // 如果操作正在进行，阻止滚轮切换频点
            if (_isOperationInProgress)
            {
                return;
            }

            // 检查鼠标是否在窗体区域内
            if (!this.Bounds.Contains(Cursor.Position))
            {
                return;
            }

            // 计算新的频率索引
            int newFrequencyIndex;
            if (e.Delta < 0)
            {
                newFrequencyIndex = _frequencyIndex >= 4 ? 1 : _frequencyIndex + 1;
            }
            else
            {
                newFrequencyIndex = _frequencyIndex <= 1 ? 4 : _frequencyIndex - 1;
            }

            // 如果频率没有变化则不处理
            if (newFrequencyIndex == _frequencyIndex)
            {
                return;
            }

            // 更新频率索引
            _frequencyIndex = newFrequencyIndex;

            // 获取对应的频率值
            double frequencyMHz = _calibrationLogic.GetFrequencyValue(_frequencyIndex);

            // 更新按钮选中状态
            button3330.Checked = (_frequencyIndex == 1);
            button3350.Checked = (_frequencyIndex == 2);
            button3370.Checked = (_frequencyIndex == 3);
            button3390.Checked = (_frequencyIndex == 4);

            try
            {
                _instrumentManager.SendFrequencyCommand(frequencyMHz);
                _instrumentManager.SignalGenerator.SetFrequency(frequencyMHz);
                CalculateAddresses();
                UpdateCalibrationControls();
                LogMessage($"滚轮切换频率：{frequencyMHz} MHz");
            }
            catch (Exception ex)
            {
                LogMessage($"滚轮切换频率失败：{ex.Message}");
            }
        }

        /// <summary>
        /// 初始化频率选择按钮，绑定点击事件到通用处理方法
        /// </summary>
        private void InitializeFrequencyButtons()
        {
            // 设置默认选中状态
            button3330.Checked = true;
            
            // 绑定频率选择事件到通用处理方法
            button3330.Click += FrequencyButton_Click;
            button3350.Click += FrequencyButton_Click;
            button3370.Click += FrequencyButton_Click;
            button3390.Click += FrequencyButton_Click;
        }

        /// <summary>
        /// 频率选择按钮通用事件处理方法
        /// 根据点击的按钮确定频率索引
        /// </summary>
        private void FrequencyButton_Click(object sender, EventArgs e)
        {
            int frequencyIndex = 1;
            
            // 根据按钮确定频率索引
            if (sender == button3330)
            {
                frequencyIndex = 1;
            }
            else if (sender == button3350)
            {
                frequencyIndex = 2;
            }
            else if (sender == button3370)
            {
                frequencyIndex = 3;
            }
            else if (sender == button3390)
            {
                frequencyIndex = 4;
            }
            
            // 更新频率索引
            _frequencyIndex = frequencyIndex;
            
            // 获取对应的频率值
            double frequencyMHz = _calibrationLogic.GetFrequencyValue(frequencyIndex);
            
            try
            {
                // 向工装板发送频率切换命令
                _instrumentManager.SendFrequencyCommand(frequencyMHz);

                // 向信号源发送频率切换命令
                _instrumentManager.SignalGenerator.SetFrequency(frequencyMHz);

                // 计算并更新校准地址
                CalculateAddresses();
                UpdateCalibrationControls();

                LogMessage($"成功切换到频率：{frequencyMHz} MHz");
            }
            catch (Exception ex)
            {
                string errorMsg = $"频率切换失败：{ex.Message}";
                LogMessage(errorMsg);
                MessageBox.Show(errorMsg, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        /// <summary>
        /// 获取温度按钮点击事件
        /// A208适配：MCU不再被动推送温度，需主动发送0x10读状态命令获取温度
        /// 命令：0D 10 00 0A，应答：0D 10 08 <8字节DATA> 0A
        /// </summary>
        private async void getTemp_Click(object sender, EventArgs e)
        {
            try
            {
                // 禁用按钮避免重复点击
                getTemp.Enabled = false;

                LogMessage("正在读取温度...");

                // 串口读有1秒超时，放后台线程执行避免阻塞UI
                float? temperature = await Task.Run(() => _temperatureSerialPortManager.ReadStatus());

                if (temperature.HasValue)
                {
                    // 温度显示与温度范围自动联动
                    // 显式调用以确保在UI线程同步完成（ReadStatus在后台线程执行，不触发事件）
                    OnTemperatureUpdated(temperature.Value);

                    LogMessage($"当前温度: {temperature.Value:F1}℃");
                }
                else
                {
                    LogMessage("读取温度失败");
                    MessageBox.Show("读取温度失败，请检查温度串口连接。", "提示",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            catch (Exception ex)
            {
                string errorMsg = $"获取温度失败：{ex.Message}";
                LogMessage(errorMsg);
                MessageBox.Show(errorMsg, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                getTemp.Enabled = true;
            }
        }

        /// <summary>
        /// 温度更新事件处理，当收到新的温度数据时触发
        /// </summary>
        /// <param name="temperature">最新温度值</param>
        private void OnTemperatureUpdated(float temperature)
        {
            // 确保在UI线程中更新温度显示
            // 使用BeginInvoke：温度为持续推送，若同步Invoke会阻塞串口接收线程
            // 导致协议应答帧处理延迟
            if (this.InvokeRequired)
            {
                this.BeginInvoke(new Action<float>(OnTemperatureUpdated), temperature);
                return;
            }

            // 更新当前温度存储
            _currentTemperature = temperature;

            // 更新温度显示标签
            UpdateTemperatureDisplay(temperature);

            // 如果开启了自动更新，则根据温度值自动选择温度范围
            if (_autoUpdateTemp)
            {
                UpdateTempComboBoxByTemperature(temperature);
            }
        }

        /// <summary>
        /// 日志事件处理，将温度串口的日志信息显示到jztextlog控件上
        /// </summary>
        /// <param name="message">日志消息内容</param>
        private void OnLogMessage(string message)
        {
            // 确保在UI线程中更新日志控件
            // 使用BeginInvoke而非Invoke：接收线程正在等待应答，
            // 若同步Invoke会与UI线程互锁导致读超时
            if (this.InvokeRequired)
            {
                this.BeginInvoke(new Action<string>(OnLogMessage), message);
                return;
            }

            // 检查日志控件是否已被释放，避免ObjectDisposedException
            if (jztextlog != null && !jztextlog.IsDisposed && jztextlog.IsHandleCreated)
            {
                // 将日志信息追加到jztextlog控件
                jztextlog.AppendText(message + Environment.NewLine);
                jztextlog.ScrollToCaret();
            }
        }

        /// <summary>
        /// 记录日志到校准界面的日志控件上
        /// </summary>
        /// <param name="message">日志信息</param>
        private void LogMessage(string message)
        {
            // 确保在UI线程中更新日志控件
            if (this.InvokeRequired)
            {
                this.BeginInvoke(new Action<string>(LogMessage), message);
                return;
            }

            // 检查日志控件是否已被释放，避免ObjectDisposedException
            if (jztextlog != null && !jztextlog.IsDisposed && jztextlog.IsHandleCreated)
            {
                // 将日志信息追加到jztextlog控件
                jztextlog.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
                jztextlog.ScrollToCaret();
            }
        }

        /// <summary>
        /// 更新温度显示标签
        /// </summary>
        /// <param name="temperature">温度值</param>
        private void UpdateTemperatureDisplay(float temperature)
        {
            labeltemp.Text = $"温度: {temperature:F2} ℃";
        }

        /// <summary>
        /// 根据当前温度自动更新温度范围下拉框的选中项
        /// </summary>
        /// <param name="temperature">当前温度值</param>
        private void UpdateTempComboBoxByTemperature(float temperature)
        {
            if (comboBoxtemp.InvokeRequired)
            {
                comboBoxtemp.Invoke(new Action<float>(UpdateTempComboBoxByTemperature), temperature);
                return;
            }

            string rangeToSelect = _calibrationLogic.GetTemperatureRange(temperature);

            for (int i = 0; i < comboBoxtemp.Items.Count; i++)
            {
                if (comboBoxtemp.Items[i]?.ToString() == rangeToSelect)
                {
                    comboBoxtemp.SelectedIndex = i;
                    OnTemperatureSelected(comboBoxtemp.SelectedIndex);
                    break;
                }
            }
        }

        /// <summary>
        /// 根据当前选择的频率和温度索引计算校准地址
        /// 调用CalibrationAddressCalculator计算地址
        /// </summary>
        private void CalculateNormalAddresses()
        {
            if (_channelMode == "CH5")
            {
                // 五通道模式：使用五通道计算器
                _calibrationLogic.CalculateNormalAddresses(_frequencyIndex, _temperatureIndex);
            }
            else if (_channelMode == "CH8")
            {
                // 八通道模式：使用八通道计算器
                _addressCalculator8.CalculateNormalAddresses(_frequencyIndex, _temperatureIndex);
            }
        }

        /// <summary>
        /// 更新校准相关控件的显示，包括DAC和XND地址
        /// 根据当前选中的通道显示对应的校准地址
        /// 只有当地址显示控件发生变化时，才更新对应文本框的值
        /// </summary>
        /// <param name="forceUpdate">是否强制更新所有控件</param>
        private void UpdateCalibrationControls(bool forceUpdate = false)
        {
            _calibrationUIUpdater.UpdateCalibrationControls(_currentChannel, forceUpdate);
        }

        /// <summary>
        /// 温度范围选择事件处理，更新温度索引并重新计算校准地址
        /// </summary>
        /// <param name="comboBoxIndex">下拉框选中索引</param>
        private void OnTemperatureSelected(int comboBoxIndex)
        {
            if (comboBoxIndex == 0)
                _temperatureIndex = 1;
            else if (comboBoxIndex == 1)
                _temperatureIndex = 2;
            else
                _temperatureIndex = 2 * comboBoxIndex;

            CalculateAddresses();
            UpdateCalibrationControls();
        }

        /// <summary>
        /// 窗体关闭事件处理，释放温度串口资源
        /// </summary>
        private void FormCalibration_FormClosing(object sender, FormClosingEventArgs e)
        {
            _initialDelayTimer?.Stop();
            _initialDelayTimer?.Dispose();
            _repeatTimer?.Stop();
            _repeatTimer?.Dispose();

            _instrumentManager.PowerStateChanged -= OnPowerStateChanged;
            _temperatureSerialPortManager?.Dispose();
        }

        /// <summary>
        /// 电源状态变化事件处理，同步更新按钮状态
        /// </summary>
        private void OnPowerStateChanged(bool isOn)
        {
            if (this.InvokeRequired)
            {
                this.Invoke(new Action<bool>(OnPowerStateChanged), isOn);
                return;
            }

            _isPowerOn = isOn;
            if (SwitchPower != null)
            {
                if (_isPowerOn)
                {
                    SwitchPower.BackColor = Color.LightCoral;
                    SwitchPower.Text = "关闭供电";
                }
                else
                {
                    SwitchPower.BackColor = Color.LightGreen;
                    SwitchPower.Text = "开启供电";
                }
            }
        }

        /// <summary>
        /// 打开/关闭温度串口按钮点击事件
        /// 点击"打开温度串口"后直接开始接收温度数据，无需额外操作
        /// </summary>
        private void openTempSerialPort_Click(object sender, EventArgs e)
        {
            string tempPort = TempSerialPort.SelectedItem?.ToString() ?? "";

            if (string.IsNullOrEmpty(tempPort))
            {
                MessageBox.Show("请选择温度传感器串口", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (openTempSerialPort.Text == "打开温度串口")
            {
                // 打开温度串口，打开后自动接收温度数据
                bool success = _temperatureSerialPortManager.OpenPort(tempPort);
                if (success)
                {
                    openTempSerialPort.Text = "关闭温度串口";
                    
                    // 开启串口时，自动选中自动更新复选框
                    checkBoxAuto.Checked = true;
                }
                else
                {
                    MessageBox.Show("打开温度串口失败", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
            else
            {
                // 关闭温度串口，停止接收温度数据
                _temperatureSerialPortManager.ClosePort();
                openTempSerialPort.Text = "打开温度串口";
            }
        }

        /// <summary>
        /// 温度范围下拉框选择改变事件
        /// </summary>
        private void comboBoxtemp_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (comboBoxtemp.SelectedIndex >= 0)
            {
                OnTemperatureSelected(comboBoxtemp.SelectedIndex);
            }
        }
        
        /// <summary>
        /// 模式选择控件事件处理程序
        /// </summary>
        private async void Mode_CheckedChanged(object sender, EventArgs e)
        {
            if (sender is RadioButton radioButton && radioButton.Checked)
            {
                if (radioButton == normal)
                {
                    _currentMode = "normal";
                    await _instrumentManager.SendNormalModeCommandsAsync();
                }
                else if (radioButton == antenna)
                {
                    // A208适配：天线模式已禁用，若因代码路径误入则回退到正常模式
                    LogMessage("A208仅支持正常模式，天线模式不可用");
                    _currentMode = "normal";
                    normal.Checked = true;
                    return;
                }
                
                // 更新 CalibrationUIUpdater 的模式状态
                _calibrationUIUpdater.SetCurrentMode(_currentMode);
                
                // 根据新的模式重新计算地址
                CalculateAddresses();
                
                // 更新 UI 控件显示
                UpdateCalibrationControls();
                
                LogMessage($"成功切换到模式：{_currentMode}");
            }
        }
        
        /// <summary>
        /// 模式选择下拉框事件处理程序
        /// 处理五通道(CH5)和八通道(CH8)模式切换
        /// A208适配：恒为CH5，禁用CH8切换
        /// </summary>
        private void ModeChance_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (modechance.SelectedItem == null) return;

            string selectedMode = modechance.SelectedItem.ToString();

            if (selectedMode == "CH5")
            {
                // 五通道模式：禁用通道6、7、8
                jzchannel6.Enabled = false;
                jzchannel7.Enabled = false;
                jzchannel8.Enabled = false;

                // 如果当前选中的是通道6、7或8，则自动切换到通道1
                if (jzchannel6.Checked || jzchannel7.Checked || jzchannel8.Checked)
                {
                    jzchannel1.Checked = true;
                }

                // 更新通道模式
                _channelMode = "CH5";

                // 更新UI更新器的通道模式
                _calibrationUIUpdater.SetChannelMode("CH5");

                // 重新创建验证服务实例
                _verificationService = new VerificationService(
                    _instrumentManager,
                    this,
                    AddCalibrationResult,
                    LogMessage,
                    _channelMode);

                LogMessage("已切换到五通道模式(CH5)，通道6、7、8已禁用");

                // 重新计算地址
                CalculateAddresses();
            }
            else if (selectedMode == "CH8")
            {
                // A208适配：无八通道，若因代码路径误入则回退到CH5
                LogMessage("A208恒为五通道，八通道模式不可用");
                modechance.SelectedItem = "CH5";
                return;
            }
        }
        
        /// <summary>
        /// 根据当前模式计算地址
        /// </summary>
        private void CalculateAddresses()
        {
            if (_channelMode == "CH5")
            {
                // 五通道模式：使用现有计算器
                if (_currentMode == "normal")
                {
                    CalculateNormalAddresses();
                }
                else if (_currentMode == "antenna")
                {
                    _calibrationLogic.CalculateAntennaAddresses(_frequencyIndex, _temperatureIndex);
                }
            }
            else if (_channelMode == "CH8")
            {
                // 八通道模式：使用八通道计算器
                if (_currentMode == "normal")
                {
                    _addressCalculator8.CalculateNormalAddresses(_frequencyIndex, _temperatureIndex);
                }
                else if (_currentMode == "antenna")
                {
                    _addressCalculator8.CalculateAntennaAddresses(_frequencyIndex, _temperatureIndex);
                }
            }
        }

        /// <summary>
        /// 自动更新温度复选框状态改变事件
        /// </summary>
        private void checkBoxAuto_CheckedChanged(object sender, EventArgs e)
        {
            _autoUpdateTemp = checkBoxAuto.Checked;
        }

        /// <summary>
        /// 全部读取按钮点击事件，读取当前通道所有频点的校准参数
        /// </summary>
        private void AllRead_Click(object sender, EventArgs e)
        {
            DisableButtons();
            DisableFrequencyAndChannelControls();
            LogMessage("开始读取当前通道所有频点校准参数...");

            System.Threading.Tasks.Task.Run(() =>
            {
                int totalReadCount = 0;
                int originalFreqIndex = _frequencyIndex;
                int originalChannel = _currentChannel;

                try
                {
                    // A207B新协议无ROM模式/温度上报开关，直接读取
                    string currentMode = _calibrationUIUpdater.GetCurrentMode();
                    LogMessage($"当前模式: {currentMode}, 通道: {originalChannel}");

                    for (int freqIndex = 1; freqIndex <= 4; freqIndex++)
                    {
                        LogMessage($"读取频点: {freqIndex}...");

                        _frequencyIndex = freqIndex;
                        _calibrationUIUpdater.SetCurrentChannel(originalChannel);
                        if (_channelMode == "CH5")
                        {
                            if (_currentMode == "normal")
                            {
                                _calibrationLogic.CalculateNormalAddresses(_frequencyIndex, _temperatureIndex);
                            }
                            else if (_currentMode == "antenna")
                            {
                                _calibrationLogic.CalculateAntennaAddresses(_frequencyIndex, _temperatureIndex);
                            }
                        }
                        else if (_channelMode == "CH8")
                        {
                            if (_currentMode == "normal")
                            {
                                _addressCalculator8.CalculateNormalAddresses(_frequencyIndex, _temperatureIndex);
                            }
                            else if (_currentMode == "antenna")
                            {
                                _addressCalculator8.CalculateAntennaAddresses(_frequencyIndex, _temperatureIndex);
                            }
                        }

                        ushort addrDacHigh = _calibrationUIUpdater.GetCurrentAddressForControl(txtCalDacHigh);
                        _temperatureSerialPortManager.ReadEEPROM(addrDacHigh);

                        ushort addrXndHigh = _calibrationUIUpdater.GetCurrentAddressForControl(txtCalXndHigh);
                        _temperatureSerialPortManager.ReadEEPROM(addrXndHigh);

                        ushort addrXndLow = _calibrationUIUpdater.GetCurrentAddressForControl(txtCalXndLow);
                        _temperatureSerialPortManager.ReadEEPROM(addrXndLow);

                        totalReadCount += 3;
                    }

                    // 晶振地址与频点无关，只读一次当前温度区间
                    ushort addrXtalHigh = _calibrationUIUpdater.GetCurrentAddressForControl(txtCalXtalHigh);
                    _temperatureSerialPortManager.ReadEEPROM(addrXtalHigh);

                    ushort addrXtalLow = _calibrationUIUpdater.GetCurrentAddressForControl(txtCalXtalLow);
                    _temperatureSerialPortManager.ReadEEPROM(addrXtalLow);

                    totalReadCount += 2;

                    LogMessage($"读取完成，共读取 {totalReadCount} 个参数");
                }
                catch (System.Exception ex)
                {
                    LogMessage($"读取失败: {ex.Message}");
                }
                finally
                {
                    _frequencyIndex = originalFreqIndex;
                    _currentChannel = originalChannel;
                    _calibrationUIUpdater.SetCurrentChannel(originalChannel);
                    CalculateNormalAddresses();

                    this.Invoke(new System.Action(() =>
                    {
                        UpdateCalibrationControls(true);
                        EnableButtons();
                        EnableFrequencyAndChannelControls();
                    }));
                }
            });
        }

        /// <summary>
        /// 全表读取按钮点击事件
        /// 遍历 EEPROM_A208B.xlsx 表内全部地址，读取校准值并写入桌面副本文件
        /// 读取过程不依赖当前频率/通道/温度下拉选择，直接按表内地址直读 EEPROM
        /// </summary>
        private async void btnFullTableRead_Click(object sender, EventArgs e)
        {
            if (!_temperatureSerialPortManager.IsPortOpen)
            {
                MessageBox.Show("请先打开温度串口。", "提示",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string sourcePath = EepromFullTableReader.LocateSourceFile();
            if (string.IsNullOrEmpty(sourcePath))
            {
                MessageBox.Show($"未找到 {EepromFullTableReader.SourceFileName}，请确认文件已随程序发布。", "错误",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            DialogResult confirm = MessageBox.Show(
                "即将遍历全表所有温度、所有通道、所有频点读取校准值，" +
                "结果写入桌面新文件，原文件不改动。\n\n是否开始？",
                "全表读取", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (confirm != DialogResult.Yes)
            {
                return;
            }

            DisableButtons();
            DisableFrequencyAndChannelControls();
            btnFullTableRead.Enabled = false;
            UpdateFullTableProgress(0, 0, "全表读取: 准备中...");

            // 批量读取期间关闭逐条日志与数据回写，避免上千次读取刷爆界面
            _temperatureSerialPortManager.BatchReadMode = true;

            EepromFullTableReader reader = new EepromFullTableReader();

            try
            {
                EepromFullTableRunResult result = await Task.Run(() => reader.Run(
                    sourcePath,
                    address => _temperatureSerialPortManager.ReadEEPROM(address),
                    (done, total, description) =>
                    {
                        // 进度节流：每 20 项刷新一次，避免上千次 UI 消息堆积
                        if (done % 20 == 0 || done == total)
                        {
                            UpdateFullTableProgress(done, total, $"全表读取: {done}/{total}");
                        }
                    }));

                if (result.Aborted && result.FailedItem != null)
                {
                    LogMessage($"全表读取中断于: {result.FailedItem.Describe}");
                    MessageBox.Show(
                        $"读取在第 {result.ReadCount + 1} 项中断。\n\n" +
                        $"失败项: {result.FailedItem.Describe}\n\n" +
                        $"可能原因: 固件未响应该地址，或 MCU 正在复位。\n" +
                        $"请排查后重新执行。\n\n" +
                        $"已读取的 {result.ReadCount} 项已写入:\n{result.OutputPath}",
                        "全表读取中断", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                else
                {
                    LogMessage($"全表读取完成，共读取 {result.ReadCount} 项，输出: {result.OutputPath}");
                    MessageBox.Show(
                        $"全表读取完成。\n\n共读取 {result.ReadCount} 项，结果已写入:\n{result.OutputPath}",
                        "全表读取", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (Exception ex)
            {
                LogMessage($"全表读取异常: {ex.Message}");
                MessageBox.Show($"全表读取失败: {ex.Message}", "错误",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                _temperatureSerialPortManager.BatchReadMode = false;
                btnFullTableRead.Enabled = true;
                EnableButtons();
                EnableFrequencyAndChannelControls();
            }
        }

        /// <summary>
        /// 更新全表读取进度标签
        /// </summary>
        /// <param name="done">已完成数量</param>
        /// <param name="total">总数</param>
        /// <param name="text">显示文本</param>
        private void UpdateFullTableProgress(int done, int total, string text)
        {
            if (this.InvokeRequired)
            {
                this.BeginInvoke(new Action<int, int, string>(UpdateFullTableProgress), done, total, text);
                return;
            }

            lblFullTableProgress.Text = text;
        }

        /// <summary>
        /// 通道选择单选按钮通用事件处理方法
        /// 根据事件源判断当前通道号，执行通道切换逻辑
        /// </summary>
        private void Channel_CheckedChanged(object sender, EventArgs e)
        {
            if (sender is RadioButton radioButton && radioButton.Checked)
            {
                int channel = 1;
                
                // 根据单选按钮名称判断通道号
                if (radioButton == jzchannel1)
                {
                    channel = 1;
                }
                else if (radioButton == jzchannel2)
                {
                    channel = 2;
                }
                else if (radioButton == jzchannel3)
                {
                    channel = 3;
                }
                else if (radioButton == jzchannel4)
                {
                    channel = 4;
                }
                else if (radioButton == jzchannel5)
                {
                    channel = 5;
                }
                else if (radioButton == jzchannel6)
                {
                    channel = 6;
                }
                else if (radioButton == jzchannel7)
                {
                    channel = 7;
                }
                else if (radioButton == jzchannel8)
                {
                    channel = 8;
                }
                try
                {
                    // 更新当前通道
                    _currentChannel = channel;
                    
                    // 更新CalibrationUIUpdater的当前通道
                    _calibrationUIUpdater.SetCurrentChannel(channel);
                    
                    // 执行通道切换
                    _instrumentManager.SwitchChannel(channel);

                    // 天线模式下发送通道锁定命令
                    if (_currentMode == "antenna")
                    {
                        int lockCode = GetChannelLockCode(channel, _channelMode);
                        if (lockCode > 0)
                        {
                            _instrumentManager.SetChannelLock(lockCode);
                            LogMessage($"天线模式：发送通道锁定命令，锁定代码 {lockCode}");
                        }
                    }
                    
                    // 更新校准控件显示
                    UpdateCalibrationControls();
                    
                    LogMessage($"成功切换到通道 {channel}");
                }
                catch (Exception ex)
                {
                    string errorMsg = $"通道切换失败：{ex.Message}";
                    LogMessage(errorMsg);
                    MessageBox.Show(errorMsg, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        /// <summary>
        /// 通用校准参数读取方法
        /// </summary>
        /// <param name="sender">事件发送者</param>
        /// <param name="targetTextBox">目标文本框控件</param>
        /// <param name="parameterName">参数名称</param>
        private void ReadCalibrationParameter(object sender, TextBox targetTextBox, string parameterName)
        {
            try
            {
                ushort address = _calibrationUIUpdater.GetCurrentAddressForControl(targetTextBox);
                _temperatureSerialPortManager.ReadEEPROM(address);
                LogMessage($"读取{parameterName}校准值命令已发送");
            }
            catch (Exception ex)
            {
                LogMessage($"读取{parameterName}校准值失败: {ex.Message}");
            }
        }

        /// <summary>
        /// read1按钮点击事件，读取txtCalDacHigh对应的校准值
        /// </summary>
        private void read1_Click(object sender, EventArgs e)
        {
            ReadCalibrationParameter(sender, txtCalDacHigh, "DAChigh");
        }

        /// <summary>
        /// read2按钮点击事件，读取txtCalDacLow对应的校准值
        /// 注意：A208中DAClow已弃用，该功能停用
        /// </summary>
        private void read2_Click(object sender, EventArgs e)
        {
            LogMessage("DAClow在A208中已弃用，读取功能已停用");
        }

        /// <summary>
        /// read3按钮点击事件，读取txtCalXndHigh对应的校准值
        /// </summary>
        private void read3_Click(object sender, EventArgs e)
        {
            ReadCalibrationParameter(sender, txtCalXndHigh, "XNDhigh");
        }

        /// <summary>
        /// read4按钮点击事件，读取txtCalXndLow对应的校准值
        /// </summary>
        private void read4_Click(object sender, EventArgs e)
        {
            ReadCalibrationParameter(sender, txtCalXndLow, "XNDlow");
        }

        /// <summary>
        /// read5按钮点击事件，读取txtCalXtalHigh对应的校准值
        /// </summary>
        private void read5_Click(object sender, EventArgs e)
        {
            ReadCalibrationParameter(sender, txtCalXtalHigh, "晶振high");
        }

        /// <summary>
        /// read6按钮点击事件，读取txtCalXtalLow对应的校准值
        /// </summary>
        private void read6_Click(object sender, EventArgs e)
        {
            ReadCalibrationParameter(sender, txtCalXtalLow, "晶振low");
        }

        /// <summary>
        /// 通用校准参数写入方法
        /// A207B 新协议流程：写正常模式地址 → 写36db地址 → MCU软复位 → 等待生效 → 读回校验
        /// </summary>
        /// <param name="sender">事件发送者</param>
        /// <param name="targetTextBox">目标文本框控件</param>
        /// <param name="parameterName">参数名称</param>
        private void WriteCalibrationParameter(object sender, TextBox targetTextBox, string parameterName)
        {
            try
            {
                // DAClow 在A208中已弃用，不允许写入
                if (targetTextBox == txtCalDacLow)
                {
                    LogMessage($"写入{parameterName}失败 - DAClow在A208中已弃用");
                    return;
                }

                string hexValue = targetTextBox.Text.Trim();
                if (!byte.TryParse(hexValue, System.Globalization.NumberStyles.HexNumber, null, out byte value))
                {
                    LogMessage($"写入{parameterName}失败 - 无效的16进制值");
                    return;
                }

                ushort address = _calibrationUIUpdater.GetCurrentAddressForControl(targetTextBox);
                if (address == 0)
                {
                    LogMessage($"写入{parameterName}失败 - 无法获取当前地址");
                    return;
                }

                // 1. 写正常模式地址
                if (!_temperatureSerialPortManager.WriteEEPROM(address, value))
                {
                    LogMessage($"写入{parameterName}校准值失败: 地址0x{address:X4}");
                    return;
                }

                // 2. 仅在normal模式下同时写入36db模式地址
                if (_currentMode == "normal")
                {
                    WriteDb36Address(targetTextBox, parameterName, value);
                }

                // 3. 软复位使新写入的校准值生效（直写EEPROM不更新MCU校准缓存）
                if (!_temperatureSerialPortManager.SoftReset())
                {
                    LogMessage($"写入{parameterName}校准值后软复位失败");
                    return;
                }

                // 4. 等待MCU重启完成
                System.Threading.Thread.Sleep(500);

                // 5. 读回校验
                _temperatureSerialPortManager.ReadEEPROM(address);

                LogMessage($"写入{parameterName}校准值成功: 0x{value:X2} (地址: 0x{address:X4})");
            }
            catch (Exception ex)
            {
                LogMessage($"写入{parameterName}校准值失败: {ex.Message}");
            }
        }
        
        /// <summary>
        /// 写入36db模式地址
        /// 在normal模式下，写入校准值时同时写入36db模式对应的地址
        /// 注意：A208中DAClow已弃用，不再写入36db的DAClow地址
        /// </summary>
        /// <param name="targetTextBox">目标文本框控件</param>
        /// <param name="parameterName">参数名称</param>
        /// <param name="value">校准值</param>
        private void WriteDb36Address(TextBox targetTextBox, string parameterName, byte value)
        {
            try
            {
                // DAClow在A208中已弃用
                if (targetTextBox == txtCalDacLow)
                {
                    return;
                }

                // 晶振校准无36db对应地址
                if (targetTextBox == txtCalXtalHigh || targetTextBox == txtCalXtalLow)
                {
                    return;
                }

                int addressIndex = 0;

                if (_channelMode == "CH5")
                {
                    int startIndex = _calibrationLogic.GetStartIndexByChannel(_currentChannel);

                    if (targetTextBox == txtCalDacHigh)
                        addressIndex = startIndex;
                    else if (targetTextBox == txtCalXndHigh)
                        addressIndex = startIndex + 10;
                    else if (targetTextBox == txtCalXndLow)
                        addressIndex = startIndex + 11;

                    _calibrationLogic.CalculateDb36Addresses(_frequencyIndex, _temperatureIndex);
                    ushort db36Address = (ushort)_calibrationLogic.GetDb36AddressDecimal(addressIndex);

                    if (db36Address > 0)
                    {
                        _temperatureSerialPortManager.WriteEEPROM(db36Address, value);
                        LogMessage($"写入36db[{parameterName}]校准值成功: 0x{value:X2} (地址: 0x{db36Address:X4})");
                    }
                }
                else if (_channelMode == "CH8")
                {
                    int paramType = 0;
                    if (targetTextBox == txtCalDacHigh)
                        paramType = 1;
                    else if (targetTextBox == txtCalXndHigh)
                        paramType = 3;
                    else if (targetTextBox == txtCalXndLow)
                        paramType = 4;

                    if (paramType > 0)
                    {
                        addressIndex = _addressCalculator8.GetNormalAddressIndex(_currentChannel, paramType);

                        _addressCalculator8.CalculateDb36Addresses(_frequencyIndex, _temperatureIndex);
                        ushort db36Address = (ushort)_addressCalculator8.GetDb36AddressDecimal(addressIndex);

                        if (db36Address > 0)
                        {
                            _temperatureSerialPortManager.WriteEEPROM(db36Address, value);
                            LogMessage($"写入36db[{parameterName}]校准值成功: 0x{value:X2} (地址: 0x{db36Address:X4})");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogMessage($"写入36db[{parameterName}]校准值失败: {ex.Message}");
            }
        }

        /// <summary>
        /// write1按钮点击事件，写入txtCalDacHigh对应的校准值
        /// </summary>
        private void write1_Click(object sender, EventArgs e)
        {
            WriteCalibrationParameter(sender, txtCalDacHigh, "DAChigh");
        }

        /// <summary>
        /// write2按钮点击事件，写入txtCalDacLow对应的校准值
        /// 注意：A208中DAClow已弃用，该功能停用
        /// </summary>
        private void write2_Click(object sender, EventArgs e)
        {
            LogMessage("DAClow在A208中已弃用，写入功能已停用");
        }

        /// <summary>
        /// write3按钮点击事件，写入txtCalXndHigh对应的校准值
        /// </summary>
        private void write3_Click(object sender, EventArgs e)
        {
            WriteCalibrationParameter(sender, txtCalXndHigh, "XNDhigh");
        }

        /// <summary>
        /// write4按钮点击事件，写入txtCalXndLow对应的校准值
        /// </summary>
        private void write4_Click(object sender, EventArgs e)
        {
            WriteCalibrationParameter(sender, txtCalXndLow, "XNDlow");
        }

        /// <summary>
        /// write5按钮点击事件，写入txtCalXtalHigh对应的校准值
        /// </summary>
        private void write5_Click(object sender, EventArgs e)
        {
            WriteCalibrationParameter(sender, txtCalXtalHigh, "晶振high");
        }

        /// <summary>
        /// write6按钮点击事件，写入txtCalXtalLow对应的校准值
        /// </summary>
        private void write6_Click(object sender, EventArgs e)
        {
            WriteCalibrationParameter(sender, txtCalXtalLow, "晶振low");
        }

        /// <summary>
        /// EEPROM数据接收事件处理方法
        /// 当收到EEPROM响应时触发，更新对应的文本框
        /// </summary>
        /// <param name="address">EEPROM地址</param>
        /// <param name="value">读取到的值</param>
        private void OnEepromDataReceived(ushort address, byte value)
        {
            try
            {
                LogMessage($"收到EEPROM数据 - 地址: 0x{address:X4}, 值: 0x{value:X2}");
                
                // 更新校准数据缓存
                _calibrationLogic.UpdateCalibrationCache(address, value);
                
                // 更新UI控件
                _calibrationUIUpdater.UpdateEEPROMDataToUI(address, value);
            }
            catch (Exception ex)
            {
                LogMessage($"处理EEPROM数据失败: {ex.Message}");
            }
        }

        /// <summary>
        /// DAChigh上箭头按钮点击事件
        /// </summary>
        private void btnUpDacHigh_Click(object sender, EventArgs e)
        {
            _calibrationUIUpdater.AdjustNumericValue(txtCalDacHigh, 1);
        }

        /// <summary>
        /// DAChigh下箭头按钮点击事件
        /// </summary>
        private void btnDownDacHigh_Click(object sender, EventArgs e)
        {
            _calibrationUIUpdater.AdjustNumericValue(txtCalDacHigh, -1);
        }

        /// <summary>
        /// DAClow上箭头按钮点击事件
        /// </summary>
        private void btnUpDacLow_Click(object sender, EventArgs e)
        {
            _calibrationUIUpdater.AdjustNumericValue(txtCalDacLow, 16);
        }

        /// <summary>
        /// DAClow下箭头按钮点击事件
        /// </summary>
        private void btnDownDacLow_Click(object sender, EventArgs e)
        {
            _calibrationUIUpdater.AdjustNumericValue(txtCalDacLow, -16);
        }

        /// <summary>
        /// XND2261high上箭头按钮点击事件
        /// </summary>
        private void btnUpXndHigh_Click(object sender, EventArgs e)
        {
            _calibrationUIUpdater.AdjustNumericValue(txtCalXndHigh, 1);
        }

        /// <summary>
        /// XND2261high下箭头按钮点击事件
        /// </summary>
        private void btnDownXndHigh_Click(object sender, EventArgs e)
        {
            _calibrationUIUpdater.AdjustNumericValue(txtCalXndHigh, -1);
        }

        /// <summary>
        /// XND2261low上箭头按钮点击事件
        /// </summary>
        private void btnUpXndLow_Click(object sender, EventArgs e)
        {
            _calibrationUIUpdater.AdjustNumericValue(txtCalXndLow, 1);
        }

        /// <summary>
        /// XND2261low下箭头按钮点击事件
        /// </summary>
        private void btnDownXndLow_Click(object sender, EventArgs e)
        {
            _calibrationUIUpdater.AdjustNumericValue(txtCalXndLow, -1);
        }

        /// <summary>
        /// 晶振high上箭头按钮点击事件
        /// </summary>
        private void btnUpXtalHigh_Click(object sender, EventArgs e)
        {
            _calibrationUIUpdater.AdjustNumericValue(txtCalXtalHigh, 1);
        }

        /// <summary>
        /// 晶振high下箭头按钮点击事件
        /// </summary>
        private void btnDownXtalHigh_Click(object sender, EventArgs e)
        {
            _calibrationUIUpdater.AdjustNumericValue(txtCalXtalHigh, -1);
        }

        /// <summary>
        /// 晶振low上箭头按钮点击事件
        /// </summary>
        private void btnUpXtalLow_Click(object sender, EventArgs e)
        {
            _calibrationUIUpdater.AdjustNumericValue(txtCalXtalLow, 1);
        }

        /// <summary>
        /// 晶振low下箭头按钮点击事件
        /// </summary>
        private void btnDownXtalLow_Click(object sender, EventArgs e)
        {
            _calibrationUIUpdater.AdjustNumericValue(txtCalXtalLow, -1);
        }

        /// <summary>
        /// SwitchPower按钮点击事件，控制ODP0603电源的开启和关闭
        /// </summary>
        private void SwitchPower_Click(object sender, EventArgs e)
        {
            try
            {
                _isPowerOn = !_isPowerOn;
                
                _instrumentManager.ODP3063.EnableChannel2Output(_isPowerOn);
                _instrumentManager.SetPowerState(_isPowerOn);
                
                if (_isPowerOn)
                {
                    SwitchPower.BackColor = Color.LightCoral;
                    SwitchPower.Text = "关闭供电";
                    chkRFOut.Checked = true;
                    string tempPort = TempSerialPort.SelectedItem?.ToString() ?? "";
                    if (!string.IsNullOrEmpty(tempPort))
                    {
                        _temperatureSerialPortManager.OpenPort(tempPort);
                        openTempSerialPort.Text = "关闭温度串口";
                        checkBoxAuto.Checked = true;
                    }
                    LogMessage("ODP0603电源已开启供电");
                }
                else
                {
                    SwitchPower.BackColor = Color.LightGreen;
                    SwitchPower.Text = "开启供电";
                    chkRFOut.Checked = false;
                    _temperatureSerialPortManager.ClosePort();
                    openTempSerialPort.Text = "打开温度串口";
                    LogMessage("ODP0603电源已关闭供电");
                }
            }
            catch (Exception ex)
            {
                _isPowerOn = !_isPowerOn;
                LogMessage($"控制ODP0603电源失败: {ex.Message}");
                MessageBox.Show($"控制电源失败: {ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        /// <summary>
        /// 执行验证测试的辅助方法（供温度相位一致性验证回调使用）
        /// </summary>
        private async Task ExecuteVerificationTestAsync()
        {
            try
            {
                _verificationResults.Clear();
                if (dgvCalibrationResults != null)
                {
                    dgvCalibrationResults.Rows.Clear();
                }

                LogMessage("重置模块状态：切换到3390MHz");
                _instrumentManager.SendFrequencyCommand(3390.0);
                _instrumentManager.SignalGenerator.SetFrequency(3390.0);
                
                LogMessage("重置模块状态：等待0.5秒");
                await Task.Delay(500);
                
                LogMessage("重置模块状态：切换回3330MHz");
                _instrumentManager.SendFrequencyCommand(3330.0);
                _instrumentManager.SignalGenerator.SetFrequency(3330.0);
                
                LogMessage("重置模块状态：等待2秒");
                await Task.Delay(2000);

                if (_verificationService != null)
                {
                    LogMessage("开始执行验证测试...");
                    await _verificationService.RunVerificationTest();
                    LogMessage("验证测试完成");

                    if (_isUlw2Mode && _verificationResults.Count > 0)
                    {
                        LogMessage("ulw2模式：开始自动导出验证结果...");
                        ExportVerificationResults();
                    }
                }
            }
            catch (Exception ex)
            {
                LogMessage($"执行验证测试失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 开始验证按钮点击事件
        /// 验证仪器连接状态后启动验证流程
        /// </summary>
        private async void btnStartVerification_Click(object sender, EventArgs e)
        {
            if (dgvCalibrationResults != null)
            {
                dgvCalibrationResults.Rows.Clear();
            }
            
            _verificationResults.Clear();

            DisableButtons();
            DisableFrequencyAndChannelControls();

            try
            {
                LogMessage("重置模块状态：切换到3390MHz");
                _instrumentManager.SendFrequencyCommand(3390.0);
                _instrumentManager.SignalGenerator.SetFrequency(3390.0);
                
                LogMessage("重置模块状态：等待0.5秒");
                await Task.Delay(500);
                
                LogMessage("重置模块状态：切换回3330MHz");
                _instrumentManager.SendFrequencyCommand(3330.0);
                _instrumentManager.SignalGenerator.SetFrequency(3330.0);
                
                LogMessage("重置模块状态：等待2秒");
                await Task.Delay(2000);
            }
            catch (Exception ex)
            {
                LogMessage($"重置模块状态失败: {ex.Message}");
            }

            try
            {
                if (_verificationService != null)
                {
                    LogMessage("开始执行验证测试...");
                    await _verificationService.RunVerificationTest();
                    LogMessage("验证测试完成");
                }
            }
            catch (TimeoutException ex)
            {
                LogMessage($"[严重] 测试超时: {ex.Message}");
                MessageBox.Show($"测试超时，请检查仪器连接状态。\n\n详细信息: {ex.Message}", 
                    "测试超时", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch (OperationCanceledException ex)
            {
                LogMessage($"[取消] 测试被取消: {ex.Message}");
            }
            catch (Exception ex)
            {
                LogMessage($"测试过程中发生错误: {ex.Message}");
                MessageBox.Show($"测试过程中发生错误:\n{ex.Message}", 
                    "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                EnableButtons();
                EnableFrequencyAndChannelControls();

                _instrumentManager.DisconnectZNB8();

                if (_isUlw2Mode && _verificationResults.Count > 0)
                {
                    LogMessage("ulw2模式：开始自动导出验证结果...");
                    ExportVerificationResults();
                }
            }
        }

        /// <summary>
        /// ulw2按钮点击事件，实现ulw2模式切换功能
        /// </summary>
        private void ultraWork2_Click(object sender, EventArgs e)
        {
            try
            {
                // 切换ulw2模式状态
                _isUlw2Mode = !_isUlw2Mode;

                if (_isUlw2Mode)
                {
                    // 进入ulw2模式，改变窗体边框颜色为红色
                    this.FormBorderStyle = FormBorderStyle.Fixed3D;
                    this.BackColor = Color.FromArgb(255, 240, 240); // 浅红色背景作为提示
                    LogMessage("已进入ulw2模式，验证测试完成后将自动导出结果");
                }
                else
                {
                    // 退出ulw2模式，恢复默认颜色
                    this.FormBorderStyle = FormBorderStyle.Fixed3D;
                    this.BackColor = SystemColors.Control;
                    LogMessage("已退出ulw2模式");
                }
            }
            catch (Exception ex)
            {
                LogMessage($"ulw2模式切换失败: {ex.Message}");
            }
        }

        /// <summary>
        /// ulw1按钮点击事件，将当前温度区间的校准参数复制到用户选择的温度区间
        /// </summary>
        private void ultraWork1_Click(object sender, EventArgs e)
        {
            try
            {
                using (var form = new FormTemperatureSelection(comboBoxtemp.SelectedIndex))
                {
                    form.StartPosition = FormStartPosition.CenterParent;

                    if (form.ShowDialog() != DialogResult.OK)
                    {
                        LogMessage("用户取消操作");
                        return;
                    }

                    int targetComboBoxIndex = form.SelectedTemperatureIndex;
                    if (targetComboBoxIndex < 0)
                    {
                        LogMessage("未选择目标温度区间");
                        return;
                    }

                    int currentComboBoxIndex = comboBoxtemp.SelectedIndex;
                    if (targetComboBoxIndex == currentComboBoxIndex)
                    {
                        MessageBox.Show("目标温度区间不能与当前温度区间相同", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }

                    // 计算目标温度索引
                    int targetTempIndex = CalculateTemperatureIndex(targetComboBoxIndex);

                    // 弹出确认对话框
                    string currentTemp = comboBoxtemp.Items[currentComboBoxIndex]?.ToString() ?? "未知";
                    string targetTemp = comboBoxtemp.Items[targetComboBoxIndex]?.ToString() ?? "未知";
                    DialogResult result = MessageBox.Show(
                        $"确定将 {currentTemp} 的校准参数写入到 {targetTemp} 吗？",
                        "确认写入", 
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Question);

                    if (result != DialogResult.Yes)
                    {
                        LogMessage("用户取消操作");
                        return;
                    }

                    LogMessage($"开始复制校准参数：从温度区间 {comboBoxtemp.Items[currentComboBoxIndex]} 到 {comboBoxtemp.Items[targetComboBoxIndex]}");

                    // 禁用按钮
                    DisableButtons();
                    DisableFrequencyAndChannelControls();

                    // 在后台线程执行参数复制
                    System.Threading.Tasks.Task.Run(() =>
                    {
                        int totalParams = 0;
                        int originalFreqIndex = _frequencyIndex;
                        int originalTempIndex = _temperatureIndex;
                        int originalChannel = _currentChannel;

                        try
                        {
                            // A207B新协议无ROM模式/温度上报开关，直接读写
                            // 获取当前模式信息
                            int channelCount = (_channelMode == "CH5") ? 5 : 8;
                            bool isNormalMode = (_currentMode == "normal");

                            LogMessage($"当前模式: {_channelMode}, {_currentMode}");

                            // 读取源温度的参数（遍历所有通道和所有频点）
                            LogMessage("开始读取源温度参数...");
                            // 每个频点3个参数：DAChigh, XNDhigh, XNDlow（DAClow已弃用）
                            for (int channel = 1; channel <= channelCount; channel++)
                            {
                                for (int freq = 1; freq <= 4; freq++)
                                {
                                    // 设置当前频率和通道
                                    _frequencyIndex = freq;
                                    _currentChannel = channel;
                                    _calibrationUIUpdater.SetCurrentChannel(channel);

                                    // 计算源温度的地址
                                    CalculateAddressesForTemperature(_temperatureIndex);

                                    // 读取3个参数的地址：DAChigh, XNDhigh, XNDlow
                                    ushort addrDacHigh = _calibrationUIUpdater.GetCurrentAddressForControl(txtCalDacHigh);
                                    LogMessage($"读取DAChigh[通道{channel}频点{freq}]: 地址 0x{addrDacHigh:X4}");
                                    _temperatureSerialPortManager.ReadEEPROM(addrDacHigh);

                                    ushort addrXndHigh = _calibrationUIUpdater.GetCurrentAddressForControl(txtCalXndHigh);
                                    _temperatureSerialPortManager.ReadEEPROM(addrXndHigh);

                                    ushort addrXndLow = _calibrationUIUpdater.GetCurrentAddressForControl(txtCalXndLow);
                                    _temperatureSerialPortManager.ReadEEPROM(addrXndLow);
                                }
                            }

                            // 等待读取完成
                            System.Threading.Thread.Sleep(1000);

                            LogMessage("读取完成，开始写入目标温度区间...");

                            // 写入目标温度的参数（遍历所有通道和所有频点）
                            for (int channel = 1; channel <= channelCount; channel++)
                            {
                                for (int freq = 1; freq <= 4; freq++)
                                {
                                    // 设置当前频率和通道
                                    _frequencyIndex = freq;
                                    _currentChannel = channel;
                                    _calibrationUIUpdater.SetCurrentChannel(channel);
                                    _temperatureIndex = originalTempIndex;

                                    // 计算源温度的地址
                                    CalculateAddressesForTemperature(_temperatureIndex);

                                    // 获取源地址
                                    ushort sourceAddrDacHigh = _calibrationUIUpdater.GetCurrentAddressForControl(txtCalDacHigh);
                                    ushort sourceAddrXndHigh = _calibrationUIUpdater.GetCurrentAddressForControl(txtCalXndHigh);
                                    ushort sourceAddrXndLow = _calibrationUIUpdater.GetCurrentAddressForControl(txtCalXndLow);

                                    // 获取源值
                                    byte valDacHigh = 0, valXndHigh = 0, valXndLow = 0;
                                    _calibrationLogic.TryGetCalibrationValue(sourceAddrDacHigh, out valDacHigh);
                                    _calibrationLogic.TryGetCalibrationValue(sourceAddrXndHigh, out valXndHigh);
                                    _calibrationLogic.TryGetCalibrationValue(sourceAddrXndLow, out valXndLow);

                                    // 计算目标温度的地址
                                    _temperatureIndex = targetTempIndex;
                                    CalculateAddressesForTemperature(_temperatureIndex);

                                    // 写入DAChigh
                                    ushort targetAddrDacHigh = _calibrationUIUpdater.GetCurrentAddressForControl(txtCalDacHigh);
                                    _temperatureSerialPortManager.WriteEEPROM(targetAddrDacHigh, valDacHigh);
                                    LogMessage($"写入DAChigh[通道{channel}频点{freq}]: 源地址 0x{sourceAddrDacHigh:X4}, 目标地址 0x{targetAddrDacHigh:X4}, 值 0x{valDacHigh:X2}");

                                    // 写入XNDhigh
                                    ushort targetAddrXndHigh = _calibrationUIUpdater.GetCurrentAddressForControl(txtCalXndHigh);
                                    _temperatureSerialPortManager.WriteEEPROM(targetAddrXndHigh, valXndHigh);
                                    LogMessage($"写入XNDhigh[通道{channel}频点{freq}]: 源地址 0x{sourceAddrXndHigh:X4}, 目标地址 0x{targetAddrXndHigh:X4}, 值 0x{valXndHigh:X2}");

                                    // 写入XNDlow
                                    ushort targetAddrXndLow = _calibrationUIUpdater.GetCurrentAddressForControl(txtCalXndLow);
                                    _temperatureSerialPortManager.WriteEEPROM(targetAddrXndLow, valXndLow);
                                    LogMessage($"写入XNDlow[通道{channel}频点{freq}]: 源地址 0x{sourceAddrXndLow:X4}, 目标地址 0x{targetAddrXndLow:X4}, 值 0x{valXndLow:X2}");

                                    // 写入36db地址（仅normal模式）
                                    if (isNormalMode)
                                    {
                                        _frequencyIndex = freq;
                                        _temperatureIndex = targetTempIndex;

                                        WriteDb36Address(txtCalDacHigh, "DAChigh", valDacHigh);
                                        WriteDb36Address(txtCalXndHigh, "XNDhigh", valXndHigh);
                                        WriteDb36Address(txtCalXndLow, "XNDlow", valXndLow);
                                    }

                                    // 统计参数数量
                                    totalParams += 3;
                                }

                                // 每个通道写入完成后等待2秒，确保EEPROM写入稳定
                                LogMessage($"通道{channel}写入完成，等待2秒...");
                                System.Threading.Thread.Sleep(2000);
                            }

                            // A207B新协议：直写EEPROM不更新MCU校准缓存，全部写完后软复位一次使新值生效
                            LogMessage("全部参数写入完成，发送MCU软复位...");
                            _temperatureSerialPortManager.SoftReset();
                            System.Threading.Thread.Sleep(500);

                            LogMessage($"参数复制完成，共 {totalParams} 个参数");

                            // 显示成功提示
                            this.Invoke(new System.Action(() =>
                            {
                                MessageBox.Show($"参数复制完成！共复制 {totalParams} 个参数", "成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
                            }));
                        }
                        catch (Exception ex)
                        {
                            LogMessage($"复制参数时出错: {ex.Message}");
                            this.Invoke(new System.Action(() =>
                            {
                                MessageBox.Show($"操作失败：{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                            }));
                        }
                        finally
                        {
                            // 恢复原始状态
                            _frequencyIndex = originalFreqIndex;
                            _temperatureIndex = originalTempIndex;
                            _currentChannel = originalChannel;

                            // 重新计算地址并更新UI
                            CalculateAddresses();
                            _calibrationUIUpdater.SetCurrentChannel(originalChannel);
                            this.Invoke(new System.Action(() =>
                            {
                                UpdateCalibrationControls(true);
                            }));

                            // A207B新协议无ROM模式/温度上报开关，无需恢复

                            // 启用按钮
                            this.Invoke(new System.Action(() =>
                            {
                                EnableButtons();
                                EnableFrequencyAndChannelControls();
                            }));
                        }
                    });
                }
            }
            catch (Exception ex)
            {
                LogMessage($"ulw1操作失败: {ex.Message}");
                MessageBox.Show($"操作失败：{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                EnableButtons();
                EnableFrequencyAndChannelControls();
            }
        }

        /// <summary>
        /// 根据ComboBox索引计算温度索引
        /// </summary>
        private int CalculateTemperatureIndex(int comboBoxIndex)
        {
            if (comboBoxIndex == 0)
                return 1;
            else if (comboBoxIndex == 1)
                return 2;
            else
                return 2 * comboBoxIndex;
        }

        /// <summary>
        /// 根据温度索引计算地址
        /// </summary>
        private void CalculateAddressesForTemperature(int temperatureIndex)
        {
            if (_channelMode == "CH5")
            {
                if (_currentMode == "normal")
                {
                    _calibrationLogic.CalculateNormalAddresses(_frequencyIndex, temperatureIndex);
                }
                else
                {
                    _calibrationLogic.CalculateAntennaAddresses(_frequencyIndex, temperatureIndex);
                }
            }
            else
            {
                if (_currentMode == "normal")
                {
                    _addressCalculator8.CalculateNormalAddresses(_frequencyIndex, temperatureIndex);
                }
                else
                {
                    _addressCalculator8.CalculateAntennaAddresses(_frequencyIndex, temperatureIndex);
                }
            }
        }

        /// <summary>
        /// 禁用相关按钮
        /// </summary>
        private void DisableButtons()
        {
            this.Invoke(new Action(() =>
            {
                _write2WasEnabled = write2.Enabled;
                _read2WasEnabled = read2.Enabled;

                AllRead.Enabled = false;
                write1.Enabled = false;
                write2.Enabled = false;
                write3.Enabled = false;
                write4.Enabled = false;
                write5.Enabled = false;
                write6.Enabled = false;
                read1.Enabled = false;
                read2.Enabled = false;
                read3.Enabled = false;
                read4.Enabled = false;
                read5.Enabled = false;
                read6.Enabled = false;
                ultraWork.Enabled = false;
                ultraWork2.Enabled = false;
                startPhase.Enabled = false;
                btnFullTableRead.Enabled = false;
            }));
        }

        /// <summary>
        /// 启用相关按钮
        /// </summary>
        private void EnableButtons()
        {
            this.Invoke(new Action(() =>
            {
                AllRead.Enabled = true;
                write1.Enabled = true;
                write2.Enabled = _write2WasEnabled;
                write3.Enabled = true;
                write4.Enabled = true;
                write5.Enabled = true;
                write6.Enabled = true;
                read1.Enabled = true;
                read2.Enabled = _read2WasEnabled;
                read3.Enabled = true;
                read4.Enabled = true;
                read5.Enabled = true;
                read6.Enabled = true;
                ultraWork.Enabled = true;
                ultraWork2.Enabled = true;
                startPhase.Enabled = true;
                btnFullTableRead.Enabled = true;
            }));
        }

        private void DisableFrequencyAndChannelControls()
        {
            _isOperationInProgress = true;
            this.Invoke(new Action(() =>
            {
                button3330.Enabled = false;
                button3350.Enabled = false;
                button3370.Enabled = false;
                button3390.Enabled = false;

                jzchannel1.Enabled = false;
                jzchannel2.Enabled = false;
                jzchannel3.Enabled = false;
                jzchannel4.Enabled = false;
                jzchannel5.Enabled = false;
                jzchannel6.Enabled = false;
                jzchannel7.Enabled = false;
                jzchannel8.Enabled = false;
            }));
        }

        private void EnableFrequencyAndChannelControls()
        {
            this.Invoke(new Action(() =>
            {
                button3330.Enabled = true;
                button3350.Enabled = true;
                button3370.Enabled = true;
                button3390.Enabled = true;

                jzchannel1.Enabled = true;
                jzchannel2.Enabled = true;
                jzchannel3.Enabled = true;
                jzchannel4.Enabled = true;
                jzchannel5.Enabled = true;

                if (_channelMode == "CH8")
                {
                    jzchannel6.Enabled = true;
                    jzchannel7.Enabled = true;
                    jzchannel8.Enabled = true;
                }
                else
                {
                    jzchannel6.Enabled = false;
                    jzchannel7.Enabled = false;
                    jzchannel8.Enabled = false;
                }
            }));
            _isOperationInProgress = false;
        }

        /// <summary>
        /// 常温测试菜单点击事件，隐藏当前校准窗体并显示主窗体
        /// </summary>
        private void 常温测试ToolStripMenuItem_Click(object? sender, EventArgs e)
        {
            this.Hide();
            if (_mainForm is Form1 mainForm)
            {
                mainForm.SwitchToNormalMode();
            }
        }

        private void 温箱控制ToolStripMenuItem_Click(object? sender, EventArgs e)
        {
            this.Hide();
            if (_mainForm is Form1 mainForm)
            {
                mainForm.SwitchToChamberMode();
            }
        }

        /// <summary>
        /// 导出验证测试结果到Excel
        /// </summary>
        private void ExportVerificationResults()
        {
            if (dgvCalibrationResults.Rows.Count == 0)
            {
                LogMessage("没有验证测试结果可导出");
                return;
            }

            try
            {
                if (_isUlw2Mode)
                {
                    // ulw模式：直接导出到桌面，创建新Excel文件
                    LogMessage("ulw模式：开始直接导出验证结果到桌面");
                    CreateNewExcelFile();
                }
                else
                {
                    // 非ulw模式：保持原有逻辑
                    using var dialog = new SaveFileDialog();
                    dialog.Filter = "Excel文件|*.xlsx";
                    dialog.Title = "导出验证测试结果";
                    dialog.FileName = $"验证测试结果_{DateTime.Now:yyyyMMddHHmmss}.xlsx";

                    if (dialog.ShowDialog() != DialogResult.OK)
                        return;

                    // 使用与主窗体相同的模板路径
                    var templatePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Template", "测试报告模板.xlsx");

                    // 检查模板文件是否存在
                    if (!File.Exists(templatePath))
                    {
                        LogMessage($"模板文件不存在: {templatePath}");
                        MessageBox.Show($"模板文件不存在: {templatePath}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return;
                    }

                    var service = new ExcelExportService();
                    if (service.ExportToExcel(templatePath, dialog.FileName, _verificationResults))
                    {
                        LogMessage("验证测试结果导出成功");
                        MessageBox.Show("导出成功", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                    else
                    {
                        LogMessage("验证测试结果导出失败");
                    }
                }
            }
            catch (Exception ex)
            {
                LogMessage($"导出过程中发生错误: {ex.Message}");
                if (!_isUlw2Mode)
                {
                    MessageBox.Show($"导出失败: {ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        /// <summary>
        /// 直接创建新的Excel文件或在现有文件中追加验证测试结果
        /// ulw模式下使用，不弹出提示框，直接导出到桌面
        /// </summary>
        private void CreateNewExcelFile()
        {
            try
            {
                // 获取桌面路径
                string desktopPath = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
                string fileName = "验证测试结果.xlsx";
                string outputPath = Path.Combine(desktopPath, fileName);

                LogMessage($"准备导出到桌面: {outputPath}");

                // 设置EPPlus许可证
                OfficeOpenXml.ExcelPackage.License.SetNonCommercialPersonal("Test User");

                OfficeOpenXml.ExcelPackage package;
                OfficeOpenXml.ExcelWorksheet worksheet;
                int startColumn = 1;

                if (System.IO.File.Exists(outputPath))
                {
                    // 打开现有文件
                    LogMessage("找到现有文件，准备在右侧追加数据");
                    var fileInfo = new System.IO.FileInfo(outputPath);
                    package = new OfficeOpenXml.ExcelPackage(fileInfo);
                    worksheet = package.Workbook.Worksheets["验证测试结果"];
                    
                    // 找到现有数据的最右列
                    if (worksheet.Dimension != null)
                    {
                        startColumn = worksheet.Dimension.End.Column + 1;
                        LogMessage($"现有数据最右列: {startColumn - 1}，将从列 {startColumn} 开始添加新数据");
                    }
                }
                else
                {
                    // 创建新文件
                    LogMessage("未找到现有文件，准备创建新文件");
                    package = new OfficeOpenXml.ExcelPackage();
                    worksheet = package.Workbook.Worksheets.Add("验证测试结果");
                }

                using (package)
                {
                    // 设置表头（新文件或需要新表头时）
                    if (startColumn == 1)
                    {
                        worksheet.Cells["A1"].Value = "测试值(dBm)";
                        worksheet.Cells["B1"].Value = "测试时间(温度)";

                        // 设置表头样式（加粗、居中）
                        using var headerRange = worksheet.Cells["A1:B1"];
                        headerRange.Style.Font.Bold = true;
                        headerRange.Style.Fill.PatternType = OfficeOpenXml.Style.ExcelFillStyle.Solid;
                        headerRange.Style.Fill.BackgroundColor.SetColor(System.Drawing.Color.LightGray);
                        headerRange.Style.HorizontalAlignment = OfficeOpenXml.Style.ExcelHorizontalAlignment.Center;
                        headerRange.Style.VerticalAlignment = OfficeOpenXml.Style.ExcelVerticalAlignment.Center;
                    }
                    else
                    {
                        // 在现有文件中添加新的表头
                        worksheet.Cells[1, startColumn].Value = "测试值(dBm)";
                        worksheet.Cells[1, startColumn + 1].Value = "测试时间(温度)";

                        // 设置新表头样式（加粗、居中）
                        using var headerRange = worksheet.Cells[1, startColumn, 1, startColumn + 1];
                        headerRange.Style.Font.Bold = true;
                        headerRange.Style.Fill.PatternType = OfficeOpenXml.Style.ExcelFillStyle.Solid;
                        headerRange.Style.Fill.BackgroundColor.SetColor(System.Drawing.Color.LightGray);
                        headerRange.Style.HorizontalAlignment = OfficeOpenXml.Style.ExcelHorizontalAlignment.Center;
                        headerRange.Style.VerticalAlignment = OfficeOpenXml.Style.ExcelVerticalAlignment.Center;
                    }

                    // 填充数据
                    int row = 2;
                    foreach (DataGridViewRow dgvRow in dgvCalibrationResults.Rows)
                    {
                        if (dgvRow.Cells[1].Value != null)
                        {
                            worksheet.Cells[row, startColumn].Value = dgvRow.Cells[1].Value.ToString();
                            
                            string timeFormat = $"{DateTime.Now.ToString("MM-dd HH:mm:ss")} {_currentTemperature:F1}℃";
                            worksheet.Cells[row, startColumn + 1].Value = timeFormat;
                            
                            worksheet.Cells[row, startColumn].Style.HorizontalAlignment = OfficeOpenXml.Style.ExcelHorizontalAlignment.Center;
                            worksheet.Cells[row, startColumn].Style.VerticalAlignment = OfficeOpenXml.Style.ExcelVerticalAlignment.Center;
                            worksheet.Cells[row, startColumn + 1].Style.HorizontalAlignment = OfficeOpenXml.Style.ExcelHorizontalAlignment.Center;
                            worksheet.Cells[row, startColumn + 1].Style.VerticalAlignment = OfficeOpenXml.Style.ExcelVerticalAlignment.Center;
                            
                            row++;
                        }
                    }

                    // 自动调整列宽
                    worksheet.Cells[1, startColumn, row - 1, startColumn + 1].AutoFitColumns();

                    // 保存文件
                    if (System.IO.File.Exists(outputPath))
                    {
                        package.Save();
                    }
                    else
                    {
                        package.SaveAs(new System.IO.FileInfo(outputPath));
                    }

                    LogMessage($"验证测试结果已成功导出到桌面: {fileName}");
                }
            }
            catch (Exception ex)
            {
                LogMessage($"创建Excel文件失败: {ex.Message}");
            }
        }

        private void StartLongPress(TextBox targetTextBox, int direction)
        {
            _targetTextBox = targetTextBox;
            _repeatDirection = direction;
            _initialDelayTimer.Start();
        }

        private void StopLongPress()
        {
            _initialDelayTimer.Stop();
            _repeatTimer.Stop();
        }

        private void OnInitialDelayTimerTick(object? sender, EventArgs e)
        {
            _initialDelayTimer.Stop();
            _repeatTimer.Start();
        }

        private void OnRepeatTimerTick(object? sender, EventArgs e)
        {
            if (_targetTextBox != null)
            {
                _calibrationUIUpdater.AdjustNumericValue(_targetTextBox, _repeatDirection);
            }
        }

        private async void btnAutoCalibration_Click(object sender, EventArgs e)
        {
            if (_instrumentManager == null || !_instrumentManager.ZNB8.IsConnected)
            {
                MessageBox.Show("ZNB8未连接", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            if (_temperatureSerialPortManager == null)
            {
                MessageBox.Show("温度串口未初始化", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            btnAutoCalibration.Enabled = false;
            btnAutoCalibration.Text = "校准中...";

            try
            {
                var calibrationService = new AutoCalibrationService(
                    _instrumentManager.ZNB8,
                    _temperatureSerialPortManager.TemperatureSerialPort,
                    _calibrationLogic,
                    _addressCalculator8,
                    _channelMode);

                calibrationService.LogMessage += msg => LogMessage(msg);
                calibrationService.ProgressChanged += (current, total) =>
                {
                    if (this.InvokeRequired)
                    {
                        this.Invoke(new Action(() =>
                        {
                            btnAutoCalibration.Text = $"校准中... ({current}/{total})";
                        }));
                    }
                };

                calibrationService.ParameterWritten += (paramName, value) =>
                {
                    if (this.InvokeRequired)
                    {
                        this.Invoke(new Action(() =>
                        {
                            switch (paramName)
                            {
                                case "DacHigh":
                                    txtCalDacHigh.Text = value.ToString("X2");
                                    break;
                                case "DacLow":
                                    txtCalDacLow.Text = value.ToString("X2");
                                    break;
                                case "XndHigh":
                                    txtCalXndHigh.Text = value.ToString("X2");
                                    break;
                                case "XndLow":
                                    txtCalXndLow.Text = value.ToString("X2");
                                    break;
                            }
                        }));
                    }
                };

                var request = new CalibrationRequest
                {
                    Channel = _currentChannel,
                    FrequencyIndex = _frequencyIndex,
                    TemperatureIndex = _temperatureIndex,
                    Mode = _currentMode,
                    TargetAmplitude = 0,
                    TargetPhase = 0,
                    InitialDacHigh = ParseHexByte(txtCalDacHigh.Text),
                    InitialDacLow = ParseHexByte(txtCalDacLow.Text),
                    InitialXndHigh = ParseHexByte(txtCalXndHigh.Text),
                    InitialXndLow = ParseHexByte(txtCalXndLow.Text)
                };

                var result = await calibrationService.CalibrateAsync(request);

                if (result.Success)
                {
                    MessageBox.Show(
                        $"校准完成！\n\n" +
                        $"幅度: {result.FinalAmplitude:F2}\n" +
                        $"相位: {result.FinalPhase:F2}\n" +
                        $"迭代次数: {result.Iterations}",
                        "成功",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
                else
                {
                    MessageBox.Show(
                        $"校准未完全收敛\n\n" +
                        $"原因: {result.Message}\n" +
                        $"最终幅度: {result.FinalAmplitude:F2}\n" +
                        $"最终相位: {result.FinalPhase:F2}",
                        "警告",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"校准失败: {ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                LogMessage($"自动校准异常: {ex.Message}");
            }
            finally
            {
                btnAutoCalibration.Enabled = true;
                btnAutoCalibration.Text = "自动校准";
            }
        }

        private byte ParseHexByte(string hexString)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(hexString))
                    return 0;
                hexString = hexString.Trim();
                if (byte.TryParse(hexString, System.Globalization.NumberStyles.HexNumber, null, out byte value))
                    return value;
                return 0;
            }
            catch
            {
                return 0;
            }
        }

        private void chkRFOut_CheckedChanged(object sender, EventArgs e)
        {
            if (chkRFOut.Checked)
            {
                _instrumentManager.SignalGenerator.EnableModulation(false);
                _instrumentManager.SignalGenerator.EnableOutput(true);
            }
            else
            {
                _instrumentManager.SignalGenerator.EnableOutput(false);
            }
        }

        /// <summary>
        /// inLoss文本框内容改变事件，用于设置信号源功率
        /// 计算公式：功率 = -50 + 输入值
        /// </summary>
        private void inLoss_TextChanged(object sender, EventArgs e)
        {
            try
            {
                string input = inLoss.Text.Trim();
                if (double.TryParse(input, out double inLossValue))
                {
                    // 计算信号源功率：-50加上输入的数值
                    double power = -50 + inLossValue;
                    // 设置信号源功率
                    _instrumentManager.SignalGenerator.SetPower(power);
                    LogMessage($"信号源功率已设置为: {power} dBm (输入损耗: {inLossValue})");
                }
            }
            catch (Exception ex)
            {
                LogMessage($"设置信号源功率失败: {ex.Message}");
            }
        }
    }
}
