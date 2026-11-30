namespace PathwinderMgt.Services
{
    /// <summary>
    /// 隐藏的调试开关：不写入配置，重启后恢复隐藏状态。
    /// </summary>
    public static class DevFlags
    {
        /// <summary>
        /// 是否显示「设置 → 测试案例」页；在「关于 → 基本信息」连续点击版本号 5 次切换。
        /// </summary>
        public static bool ShowTestCases { get; set; }
    }
}
