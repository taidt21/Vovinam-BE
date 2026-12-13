using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using VovinamApi.Data;

namespace VovinamApi.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261213000000_QuyenRankingAndRoster")]
public class QuyenRankingAndRoster : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>("RosterJson", "PerformanceOrders", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<string>("TieSignature", "PerformanceOrders", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<int>("TiePlace", "PerformanceOrders", type: "INTEGER", nullable: true);

        // Giải cũ không lưu lịch sử thành viên. Chốt danh sách hiện có khi nâng cấp.
        migrationBuilder.Sql("""
            UPDATE PerformanceOrders AS p
            SET RosterJson = (
                SELECT json_group_array(json_object('hoTen', a.HoTen, 'namSinh', a.NamSinh))
                FROM Athletes a JOIN Registrations r ON r.AthleteId = a.Id
                WHERE r.EventId = p.EventId AND a.TeamId = p.TeamId
            )
            WHERE p.TeamId IS NOT NULL AND (
                EXISTS (SELECT 1 FROM QuyenLuotHoanThanhs t WHERE t.EventId = p.EventId AND t.TeamId = p.TeamId)
                OR EXISTS (SELECT 1 FROM QuyenJudgeScores s WHERE s.EventId = p.EventId AND s.TeamId = p.TeamId)
            );
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("TiePlace", "PerformanceOrders");
        migrationBuilder.DropColumn("TieSignature", "PerformanceOrders");
        migrationBuilder.DropColumn("RosterJson", "PerformanceOrders");
    }
}
