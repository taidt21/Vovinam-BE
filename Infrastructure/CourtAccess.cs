using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;

namespace VovinamApi.Infrastructure;

// Một quy tắc phân sân dùng chung cho REST và SignalR. Admin và thư ký chưa được
// gán sân làm việc được với mọi sân, thư ký đã gán chỉ với đúng sân của mình.
internal static class CourtAccess
{
    internal const string CourtClaim = "courtId";
    internal const string Denied = "Tài khoản thư ký được phân công cho sân khác.";

    internal static string? AssignedCourt(this ClaimsPrincipal? user)
    {
        var court = user?.FindFirst(CourtClaim)?.Value;
        return string.IsNullOrEmpty(court) ? null : court;
    }

    internal static bool CanManageCourt(this ClaimsPrincipal? user, string? courtId) =>
        user.AssignedCourt() is not string assigned || assigned == courtId;

    // Forbid() trả nội dung rỗng nên giao diện không hiện được lý do.
    internal static ObjectResult CourtDenied(this ControllerBase controller, string message = Denied) =>
        controller.StatusCode(StatusCodes.Status403Forbidden, message);
}
