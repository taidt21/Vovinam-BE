using System.Text.Json.Nodes;

namespace VovinamApi.Services;

// Đồng hồ quyền đếm lên và chỉ để tham khảo, không tự kết thúc lượt.
internal static class QuyenClock
{
    internal static double Elapsed(JsonNode state, long now)
    {
        var elapsed = CombatClock.Number(state["thoiGianDaTroiGiay"]);
        return (string?)state["trangThai"] == "dang_thi"
            ? elapsed + Math.Max(0, now - CombatClock.Number(state["capNhatDongHoLuc"])) / 1000
            : elapsed;
    }

    internal static void Apply(JsonObject next, JsonNode? current, long receivedAt)
    {
        next["thoiGianDaTroiGiay"] = current == null || (string?)next["trangThai"] == "cho_bat_dau"
            ? 0d : Elapsed(current, receivedAt);
        next["capNhatDongHoLuc"] = (double)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        next.Remove(CombatClock.StoppedByServer);
    }
}
