using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using OfficeOpenXml;

namespace 五通道自动测试.Calibration
{
    /// <summary>
    /// 全表读取计划中的一个条目
    /// 记录待读取的 EEPROM 地址以及该值在表格中的落位坐标
    /// </summary>
    public class EepromFullTableItem
    {
        /// <summary>所属工作表名</summary>
        public string SheetName { get; set; } = string.Empty;

        /// <summary>值所在行（1 基）</summary>
        public int ValueRow { get; set; }

        /// <summary>值所在列（1 基）</summary>
        public int ValueColumn { get; set; }

        /// <summary>EEPROM 地址</summary>
        public ushort Address { get; set; }

        /// <summary>行标签（A 列），如 CH_A_ATT2</summary>
        public string RowLabel { get; set; } = string.Empty;

        /// <summary>温度区间标签</summary>
        public string TemperatureLabel { get; set; } = string.Empty;

        /// <summary>频点块标签</summary>
        public string FrequencyLabel { get; set; } = string.Empty;

        /// <summary>同一工作表内的频点块序号，用于排序</summary>
        public int BlockOrder { get; set; }

        /// <summary>工作表在处理顺序中的序号</summary>
        public int SheetOrder { get; set; }

        /// <summary>用于日志展示的完整描述</summary>
        public string Describe =>
            $"{FrequencyLabel} / {TemperatureLabel} / {RowLabel} / 0x{Address:X4}";
    }

    /// <summary>
    /// 全表读取结果
    /// </summary>
    public class EepromFullTableRunResult
    {
        /// <summary>计划总数</summary>
        public int TotalCount { get; set; }

        /// <summary>实际成功读取的数量</summary>
        public int ReadCount { get; set; }

        /// <summary>第一个失败项，未失败时为 null</summary>
        public EepromFullTableItem? FailedItem { get; set; }

        /// <summary>输出的副本文件路径</summary>
        public string OutputPath { get; set; } = string.Empty;

        /// <summary>是否因读取失败而中断</summary>
        public bool Aborted => FailedItem != null;
    }

    /// <summary>
    /// EEPROM 全表读取服务
    /// 以 EEPROM_A208B.xlsx 表内的地址列为唯一依据，遍历读取全部校准值并回填到文件副本
    /// </summary>
    public class EepromFullTableReader
    {
        /// <summary>参与读取的工作表，按处理顺序</summary>
        private static readonly string[] TargetSheets = { "正常工作模式", "36dB", "晶振校准模式" };

        /// <summary>地址列单元格格式：0x + 4 位十六进制</summary>
        private static readonly Regex AddressPattern =
            new(@"^0x[0-9A-Fa-f]{4}$", RegexOptions.Compiled);

        /// <summary>A208 已弃用的 DAC 低八位行，读取时跳过（不影响其余行的地址对齐）</summary>
        private static readonly Regex DeprecatedDacLowPattern =
            new(@"^CH_[A-E]_DAC_低8位$", RegexOptions.Compiled);

        /// <summary>源文件名</summary>
        public const string SourceFileName = "EEPROM_A208B.xlsx";

        /// <summary>四个频点块对应的频率，与表的块顺序一致</summary>
        private static readonly string[] FrequencyLabels =
            { "3330MHz", "3350MHz", "3370MHz", "3390MHz" };

        /// <summary>
        /// 定位源表文件
        /// 优先取程序运行目录，其次向上查找工程目录
        /// </summary>
        /// <returns>源文件完整路径，未找到时返回空字符串</returns>
        public static string LocateSourceFile()
        {
            string? baseDir = AppDomain.CurrentDomain.BaseDirectory;
            if (!string.IsNullOrEmpty(baseDir))
            {
                string candidate = Path.Combine(baseDir, SourceFileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            DirectoryInfo? dir = baseDir != null ? new DirectoryInfo(baseDir) : null;
            for (int i = 0; i < 6 && dir != null; i++)
            {
                string candidate = Path.Combine(dir.FullName, SourceFileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
                dir = dir.Parent;
            }

            return string.Empty;
        }

        /// <summary>
        /// 执行全表读取：复制源表到桌面，按表内地址逐项读取并回填副本
        /// </summary>
        /// <param name="sourcePath">源表路径</param>
        /// <param name="readValue">读取指定地址的字节，失败返回 null</param>
        /// <param name="progress">进度回调，参数为 已完成数、总数、当前条目描述</param>
        /// <returns>读取结果</returns>
        public EepromFullTableRunResult Run(
            string sourcePath,
            Func<ushort, byte?> readValue,
            Action<int, int, string>? progress = null)
        {
            ExcelPackage.License.SetNonCommercialPersonal("Test User");

            string targetPath = BuildOutputPath();
            File.Copy(sourcePath, targetPath, true);

            EepromFullTableRunResult result = new EepromFullTableRunResult
            {
                OutputPath = targetPath
            };

            bool saved = false;
            try
            {
                using var package = new ExcelPackage(new FileInfo(targetPath));

                List<EepromFullTableItem> plan = BuildPlan(package);
                result.TotalCount = plan.Count;

                for (int i = 0; i < plan.Count; i++)
                {
                    EepromFullTableItem item = plan[i];
                    byte? value = readValue(item.Address);

                    if (!value.HasValue)
                    {
                        result.FailedItem = item;
                        break;
                    }

                    ExcelWorksheet? sheet = package.Workbook.Worksheets[item.SheetName];
                    if (sheet != null)
                    {
                        sheet.Cells[item.ValueRow, item.ValueColumn].Value =
                            "0x" + value.Value.ToString("X2");
                    }

                    result.ReadCount++;
                    progress?.Invoke(result.ReadCount, plan.Count, item.Describe);
                }

                package.Save();
                saved = true;
            }
            finally
            {
                // 保存失败时删除残留的空副本，避免桌面留下误导性文件
                if (!saved && File.Exists(targetPath))
                {
                    try
                    {
                        File.Delete(targetPath);
                    }
                    catch (IOException)
                    {
                        // 文件被占用时保留，由用户自行处理
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// 生成桌面输出文件路径
        /// </summary>
        private static string BuildOutputPath()
        {
            string desktopPath = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            string fileName = $"EEPROM_A208B_读取_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx";
            return Path.Combine(desktopPath, fileName);
        }

        /// <summary>
        /// 依据表内地址列构建读取计划
        /// </summary>
        /// <param name="package">已打开的工作簿</param>
        /// <returns>按 频点 → 温度 → 地址 升序排列的读取计划</returns>
        public List<EepromFullTableItem> BuildPlan(ExcelPackage package)
        {
            List<EepromFullTableItem> plan = new List<EepromFullTableItem>();

            for (int sheetIndex = 0; sheetIndex < TargetSheets.Length; sheetIndex++)
            {
                ExcelWorksheet? sheet = package.Workbook.Worksheets[TargetSheets[sheetIndex]];
                if (sheet == null)
                {
                    continue;
                }

                CollectSheetItems(sheet, TargetSheets[sheetIndex], sheetIndex, plan);
            }

            // 同一频点块内按地址升序，保证每个温度区间的地址连续读取
            plan.Sort((a, b) =>
            {
                int sheetCompare = a.SheetOrder.CompareTo(b.SheetOrder);
                if (sheetCompare != 0) return sheetCompare;

                int blockCompare = a.BlockOrder.CompareTo(b.BlockOrder);
                if (blockCompare != 0) return blockCompare;

                return a.Address.CompareTo(b.Address);
            });

            return plan;
        }

        /// <summary>
        /// 从单个工作表中提取读取条目
        /// </summary>
        private void CollectSheetItems(
            ExcelWorksheet sheet,
            string sheetName,
            int sheetIndex,
            List<EepromFullTableItem> plan)
        {
            if (sheet.Dimension == null)
            {
                return;
            }

            int maxRow = sheet.Dimension.End.Row;
            int maxCol = sheet.Dimension.End.Column;

            int blockOrder = -1;
            int temperatureRow = -1;

            for (int row = 1; row <= maxRow; row++)
            {
                string rowLabel = GetCellText(sheet, row, 1);

                // 频点块标题行（如 正常工作模式：3330MHz）
                if (rowLabel.Contains("MHz"))
                {
                    blockOrder++;
                    continue;
                }

                // 地址/值表头行：其上一行存放温度区间标签
                if (GetCellText(sheet, row, 2) == "地址")
                {
                    temperatureRow = row - 1;
                    continue;
                }

                // 数据行必须有行标签
                if (string.IsNullOrWhiteSpace(rowLabel))
                {
                    continue;
                }

                // A208 中 DAC 低八位地址已弃用，跳过读取
                if (DeprecatedDacLowPattern.IsMatch(rowLabel))
                {
                    continue;
                }

                string frequencyLabel = blockOrder >= 0 && blockOrder < FrequencyLabels.Length
                    ? FrequencyLabels[blockOrder]
                    : sheetName;

                for (int col = 2; col <= maxCol - 1; col += 2)
                {
                    string addressText = GetCellText(sheet, row, col);
                    if (!AddressPattern.IsMatch(addressText))
                    {
                        continue;
                    }

                    plan.Add(new EepromFullTableItem
                    {
                        SheetName = sheetName,
                        SheetOrder = sheetIndex,
                        ValueRow = row,
                        ValueColumn = col + 1,
                        Address = ushort.Parse(
                            addressText.Substring(2),
                            System.Globalization.NumberStyles.HexNumber),
                        RowLabel = rowLabel,
                        TemperatureLabel = temperatureRow > 0
                            ? GetCellText(sheet, temperatureRow, col)
                            : string.Empty,
                        FrequencyLabel = frequencyLabel,
                        BlockOrder = blockOrder
                    });
                }
            }
        }

        /// <summary>
        /// 读取单元格文本
        /// </summary>
        private static string GetCellText(ExcelWorksheet sheet, int row, int column)
        {
            return sheet.Cells[row, column].Text?.Trim() ?? string.Empty;
        }
    }
}
