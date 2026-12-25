using System.Globalization;
using System.Text.Json.Nodes;

namespace VovinamApi.Services;

// Luật đồng hồ đối kháng. Trình duyệt chỉ báo thư ký muốn làm gì, mọi mốc giờ do máy chủ tính.
internal static class CombatClock
{
    internal const double MedicalSeconds = 60;
    // Trận tự dừng do máy chủ khởi động lại. Gỡ khi thư ký đổi trạng thái trận.
    internal const string StoppedByServer = "dungDoMayChu";
    private static readonly string[] ServerFields =
        ["thoiGianConLaiGiay", "capNhatDongHoLuc", "yTeBatDauLuc", "hetHiepLuc"];

    // Số trong bản trạng thái có thể là int, long, double hoặc JSON vừa đọc từ DB.
    internal static double Number(JsonNode? node) => node != null &&
        double.TryParse(node.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : 0;

    internal static double Remaining(JsonNode state, long now)
    {
        var left = Number(state["thoiGianConLaiGiay"]);
        return (string?)state["trangThai"] is "dang_thi" or "nghi_giua_hiep"
            ? Math.Max(0, left - Math.Max(0, now - Number(state["capNhatDongHoLuc"])) / 1000)
            : left;
    }

    // Nhãn "Hiệp 1 - 00:30" của dòng nhật ký, cùng cách làm tròn với đồng hồ trên màn hình.
    internal static string? Label(JsonNode state, long now)
    {
        var left = (int)Math.Ceiling(Remaining(state, now));
        return Number(state["hiepHienTai"]) is > 0 and var round ? $"Hiệp {round} - {left / 60:00}:{left % 60:00}" : null;
    }

    // Dòng nhật ký khi gọi, hủy hoặc kết thúc y tế. Null nếu thao tác không liên quan đến y tế.
    internal static string? DescribeMedical(JsonNode before, JsonNode after)
    {
        var was = (string?)before["trangThai"];
        var now = (string?)after["trangThai"];
        if (was == now || (was != "y_te" && now != "y_te")) return null;
        static string Name(string? side) => side == "do" ? "Đỏ" : "Xanh";
        if (now == "y_te") return $"Gọi y tế cho {Name((string?)after["dangGoiYTe"])}";
        var side = (string?)before["dangGoiYTe"];
        var suffix = side == "do" ? "Do" : "Xanh";
        var count = $"lần {Number(after["soLanYTeHiep" + suffix])}/3 trong hiệp, {Number(after["soLanYTe" + suffix])}/5 cả trận";
        if (now == "da_ket_thuc")
            return (string?)after["lyDoKetThuc"] switch
            {
                "khong_tro_lai_sau_y_te" => $"Hết 60 giây y tế, {Name(side)} không trở lại, bị xử thua",
                "qua_so_lan_goi_y_te" => $"{Name(side)} bị xử thua vì quá số lần gọi y tế ({count})",
                _ => $"{Name(side)} xin thua khi y tế can thiệp",
            };
        return Number(after["soLanYTe" + suffix]) > Number(before["soLanYTe" + suffix])
            ? $"{Name(side)} trở lại sau y tế ({count})" : $"Hủy gọi y tế cho {Name(side)}";
    }

    internal static bool Expired(JsonNode state, long now) => (string?)state["trangThai"] switch
    {
        "dang_thi" => Remaining(state, now) <= 0,
        "y_te" => state["dangGoiYTe"] != null && now - Number(state["yTeBatDauLuc"]) >= MedicalSeconds * 1000,
        _ => false
    };

    // Lúc dừng tính theo thời điểm máy chủ nhận lệnh, lúc chạy tính từ khi lệnh được xử lý.
    internal static void Apply(JsonObject next, JsonObject current, bool endRound, long receivedAt, long now)
    {
        foreach (var field in ServerFields) next[field] = current[field]?.DeepClone();
        var before = (string?)current["trangThai"];
        var after = (string?)next["trangThai"];
        if (after == "cho_bat_dau")
        {
            next["thoiGianConLaiGiay"] = Number(next["thoiGianHiepGiay"]);
            next["capNhatDongHoLuc"] = (double)now;
            next["yTeBatDauLuc"] = 0d;
            next.Remove(StoppedByServer);
            return;
        }
        if (after == before) return;
        next.Remove(StoppedByServer);
        switch (after)
        {
            case "dang_thi":
                if (Number(next["hiepHienTai"]) != Number(current["hiepHienTai"]))
                    next["thoiGianConLaiGiay"] = Number(next["thoiGianHiepGiay"]);
                next["capNhatDongHoLuc"] = (double)now;
                break;
            case "nghi_giua_hiep":
                StartRest(next, now);
                break;
            case "tam_dung" when endRound && before == "dang_thi":
                next["thoiGianConLaiGiay"] = 0d;
                next["hetHiepLuc"] = (double)now;
                break;
            default:
                next["thoiGianConLaiGiay"] = Remaining(current, receivedAt);
                if (after == "y_te") next["yTeBatDauLuc"] = (double)now;
                break;
        }
    }

    private static void StartRest(JsonObject next, long now)
    {
        next["trangThai"] = "nghi_giua_hiep";
        next["thoiGianConLaiGiay"] = Number(next["thoiGianNghiGiay"]);
        next["capNhatDongHoLuc"] = (double)now;
        next["hetHiepLuc"] = (double)now;
    }

    // Hết giờ hiệp hoặc hết 60 giây y tế. Người thắng vẫn chờ thư ký xác nhận.
    internal static void Expire(JsonObject next, bool allowExtraRound, long now)
    {
        if ((string?)next["trangThai"] == "y_te")
        {
            Finish(next, (string?)next["dangGoiYTe"] == "do" ? "xanh" : "do", "khong_tro_lai_sau_y_te");
            next["dangGoiYTe"] = null;
            return;
        }

        var round = Number(next["hiepHienTai"]);
        var rounds = Number(next["tongSoHiep"]);
        var gap = Number(next["diemChinhThucDo"]) - Number(next["diemChinhThucXanh"]);
        // Hòa ở hiệp cuối thì nghỉ rồi vào đúng một hiệp phụ, nếu giải cho phép.
        if (round < rounds || (gap == 0 && round == rounds && allowExtraRound))
        {
            StartRest(next, now);
            return;
        }
        next["thoiGianConLaiGiay"] = 0d;
        next["hetHiepLuc"] = (double)now;
        if (gap == 0) next["trangThai"] = "tam_dung"; // Thư ký chọn theo bốc thăm hoặc cân hạng cân.
        else Finish(next, gap > 0 ? "do" : "xanh", round > rounds ? "diem_vang" : "thang_diem");
    }

    private static void Finish(JsonObject next, string winner, string reason)
    {
        next["trangThai"] = "da_ket_thuc";
        next["nguoiThang"] = winner;
        next["lyDoKetThuc"] = reason;
    }

    // Trả về true nếu bản lưu đã đổi. Quãng máy chủ không chạy không được trừ vào giờ thi đấu.
    internal static bool Suspend(JsonObject state, long stoppedAt, long now)
    {
        switch ((string?)state["trangThai"])
        {
            case "dang_thi":
                var left = Remaining(state, stoppedAt);
                state["thoiGianConLaiGiay"] = left;
                state["capNhatDongHoLuc"] = (double)now;
                // Hiệp đã hết đúng lúc máy chủ dừng: để nguyên cho CourtClockService kết thúc hiệp.
                if (left <= 0) return true;
                state["trangThai"] = "tam_dung";
                state[StoppedByServer] = true;
                return true;
            case "y_te":
                state["yTeBatDauLuc"] = Number(state["yTeBatDauLuc"]) + Math.Max(0, now - stoppedAt);
                return true;
            default:
                return false;
        }
    }
}
