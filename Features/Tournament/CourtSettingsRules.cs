using System.Text.Json.Nodes;
using VovinamApi.Models;

namespace VovinamApi.Services;

// Dùng chung khi lưu cài đặt sân, sửa trận đang mở và khôi phục trận. Giao diện có cùng giới hạn.
internal static class CourtSettingsRules
{
    private static readonly (string Field, string Label, int Min, int Max)[] Limits =
    [
        ("tongSoHiep", "Số hiệp", 1, 5),
        ("thoiGianHiepGiay", "Thời gian mỗi hiệp (giây)", 10, 600),
        ("thoiGianNghiGiay", "Thời gian nghỉ giữa hiệp (giây)", 10, 600),
    ];

    // Chỉ xét các trường có mặt trong dữ liệu gửi lên.
    internal static string? Error(JsonObject values)
    {
        foreach (var (field, label, min, max) in Limits)
        {
            if (!values.TryGetPropertyValue(field, out var node)) continue;
            var number = CombatClock.Number(node);
            if (number < min || number > max || number != Math.Floor(number))
                return $"{label} phải là số nguyên từ {min} đến {max}.";
        }
        return null;
    }

    internal static string? Error(CourtSettings settings) => Error(new JsonObject
    {
        ["tongSoHiep"] = settings.TongSoHiep,
        ["thoiGianHiepGiay"] = settings.ThoiGianHiepGiay,
        ["thoiGianNghiGiay"] = settings.ThoiGianNghiGiay,
    });

    // Bản cũ có thể đã lưu số 0 hoặc số âm. Coi như sân chưa có cài đặt.
    internal static CourtSettings? ValidOrNull(CourtSettings? settings) =>
        settings != null && Error(settings) == null ? settings : null;
}
