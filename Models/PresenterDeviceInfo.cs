using System.Text;

namespace FluentUSB.Models;

/// <summary>识别为翻页笔的 HID 设备信息（用于提示与设备详情）。</summary>
public sealed class PresenterDeviceInfo
{
    /// <summary>用于本地忽略/纠正名单的稳定标识（VID/PID + 产品字符串）。</summary>
    public required string Fingerprint { get; init; }

    public required string DisplayName { get; init; }

    public required string Manufacturer { get; init; }

    public required int VendorId { get; init; }

    public required int ProductId { get; init; }

    public required string ContainerId { get; init; }

    /// <summary>键盘集合上报的按键用法摘要，如 PageUp、PageDown、Esc。</summary>
    public required string UsagesSummary { get; init; }

    public required string InterfacePath { get; init; }

    public string DetailsText
    {
        get
        {
            var builder = new StringBuilder();
            builder.AppendLine($"设备名称：{DisplayName}");
            builder.AppendLine($"厂商：{(string.IsNullOrWhiteSpace(Manufacturer) ? "未知" : Manufacturer)}");
            builder.AppendLine($"VID / PID：VID_{VendorId:X4} / PID_{ProductId:X4}");
            builder.AppendLine($"按键能力：{(string.IsNullOrWhiteSpace(UsagesSummary) ? "未知" : UsagesSummary)}");
            builder.AppendLine($"设备标识：{ContainerId}");
            builder.Append($"接口路径：{InterfacePath}");
            return builder.ToString();
        }
    }
}
