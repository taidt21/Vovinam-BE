using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using VovinamApi.Data;

namespace VovinamApi.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261210000100_VectorDrawV1")]
public class VectorDrawV1 : Migration
{
    protected override void Up(MigrationBuilder b)
    {
        b.AddColumn<string>("DrawEventCode","Events",nullable:true);
        b.AddColumn<string>("DrawGroupName","Events",nullable:true);
        b.AddColumn<string>("DrawGroupName","Athletes",nullable:true);
        b.AddColumn<string>("DrawCode","PerformanceOrders",nullable:true);
        b.AddColumn<string>("DrawSignature","PerformanceOrders",nullable:true);
        b.AddColumn<string>("MemberIdsJson","PerformanceOrders",nullable:true);
        b.Sql("""
            CREATE TABLE VectorDrawAudit (
                Id INTEGER PRIMARY KEY, TournamentId TEXT NOT NULL REFERENCES Tournaments(Id) ON DELETE CASCADE,
                Source TEXT NOT NULL, FileName TEXT NOT NULL, FileHash TEXT NOT NULL, ImportedAt TEXT NOT NULL,
                Operator TEXT NOT NULL, Manifest TEXT NOT NULL
            );
            CREATE TABLE VectorDrawUnits (
                TournamentId TEXT NOT NULL REFERENCES Tournaments(Id) ON DELETE CASCADE,
                Code TEXT NOT NULL, TeamId TEXT NOT NULL REFERENCES Teams(Id) ON DELETE CASCADE,
                PRIMARY KEY(TournamentId,Code)
            );
            """);
    }
    protected override void Down(MigrationBuilder b)
    {
        b.Sql("DROP TABLE VectorDrawAudit; DROP TABLE VectorDrawUnits;");
        b.DropColumn("DrawEventCode","Events");
        b.DropColumn("DrawGroupName","Events");
        b.DropColumn("DrawGroupName","Athletes");
        foreach (var name in new[]{"DrawCode","DrawSignature","MemberIdsJson"}) b.DropColumn(name,"PerformanceOrders");
    }
}
