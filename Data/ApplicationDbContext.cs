using Microsoft.EntityFrameworkCore;
using System.Globalization;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using VovinamApi.Models;

namespace VovinamApi.Data;

public class ApplicationDbContext : DbContext
{
    public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
        : base(options) { }

    public DbSet<Team> Teams => Set<Team>();
    public DbSet<Tournament> Tournaments => Set<Tournament>(); public DbSet<Athlete> Athletes => Set<Athlete>();
    public DbSet<CompetitionEvent> Events => Set<CompetitionEvent>();
    public DbSet<Registration> Registrations => Set<Registration>();
    public DbSet<Match> Matches => Set<Match>();
    public DbSet<PerformanceOrder> PerformanceOrders => Set<PerformanceOrder>();
    public DbSet<QuyenResult> QuyenResults => Set<QuyenResult>();
    public DbSet<QuyenJudgeScore> QuyenJudgeScores => Set<QuyenJudgeScore>();
    public DbSet<TrongTai> TrongTais => Set<TrongTai>();
    public DbSet<QuyenLuotHoanThanh> QuyenLuotHoanThanhs => Set<QuyenLuotHoanThanh>();
    public DbSet<MatchLiveSnapshot> MatchLiveSnapshots => Set<MatchLiveSnapshot>();
    public DbSet<MatchLogEntryRecord> MatchLogEntries => Set<MatchLogEntryRecord>();
    public DbSet<CourtSettings> CourtSettings => Set<CourtSettings>();
    public DbSet<QuyenScoreLock> QuyenScoreLocks => Set<QuyenScoreLock>();
    public DbSet<QuyenLiveSnapshot> QuyenLiveSnapshots => Set<QuyenLiveSnapshot>();
    public DbSet<BanThuKyAccount> BanThuKyAccounts => Set<BanThuKyAccount>();
    public DbSet<TheVdvLogo> TheVdvLogos => Set<TheVdvLogo>();
    public DbSet<CanBoDoan> CanBoDoans => Set<CanBoDoan>();
    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<BanThuKyAccount>()
            .HasIndex(a => a.Username)
            .IsUnique();

        builder.Entity<Athlete>()
            .Property(a => a.AnhDaiDien)
            .HasMaxLength(2048);

        builder.Entity<Athlete>()
            .HasOne(a => a.Team)
            .WithMany(t => t.Athletes)
            .HasForeignKey(a => a.TeamId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Entity<Registration>()
            .HasOne(r => r.Athlete)
            .WithMany(a => a.Registrations)
            .HasForeignKey(r => r.AthleteId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Entity<Registration>()
            .HasOne(r => r.Event)
            .WithMany(e => e.Registrations)
            .HasForeignKey(r => r.EventId)
            .OnDelete(DeleteBehavior.Cascade);

        // 1 VĐV không đăng ký trùng 1 nội dung 2 lần — đúng ràng buộc đã
        // bàn lúc thiết kế bảng Registrations, giờ DB tự chặn thay vì phải
        // tự kiểm tra bằng tay ở tầng ứng dụng.
        builder.Entity<Registration>()
            .HasIndex(r => new { r.AthleteId, r.EventId })
            .IsUnique();

        builder.Entity<QuyenResult>().Property(r => r.Diem).HasPrecision(5, 2);
        builder.Entity<QuyenResult>().Property(r => r.DiemTru).HasPrecision(5, 2);
        builder.Entity<QuyenJudgeScore>().Property(s => s.Diem).HasPrecision(5, 2);

        // 1 sân không được có 2 người cùng là Giám định số N — nhiều người
        // ThuTuGiamDinh = null (dự bị/chưa gán) vẫn thoải mái tồn tại song
        // song vì filter loại các dòng null ra khỏi ràng buộc unique.
        if (Database.IsSqlite())
        {
            builder.Entity<TrongTai>()
                .HasIndex(t => new { t.CourtId, t.ThuTuGiamDinh })
                .IsUnique()
                .HasFilter("[ThuTuGiamDinh] IS NOT NULL");
        }
        else
        {
            // Firebird tạo chỉ mục có điều kiện trong TournamentDatabase.Create.
            builder.Entity<TrongTai>().Property(t => t.CourtId).HasMaxLength(256);
            builder.Entity<QuyenJudgeScore>().Property(s => s.GiamKhaoId).HasMaxLength(256);
            builder.Entity<Athlete>().Property(a => a.HoTen).HasMaxLength(1024);
            builder.Entity<Match>().Property(m => m.CourtId).HasMaxLength(256);
            builder.Entity<Match>().Property(m => m.TrangThai).HasMaxLength(64);
            // Điểm trong bằng chứng phân hạng phải có cùng cách biểu diễn với SQLite
            // (7.0, 9.9, 8.11). DECIMAL(18,2) vừa đổi bằng chứng, vừa có thể làm tròn điểm cũ.
            var score = new ValueConverter<decimal, string>(
                x => x.ToString("0.0###########################", CultureInfo.InvariantCulture),
                x => decimal.Parse(x, CultureInfo.InvariantCulture));
            builder.Entity<QuyenJudgeScore>().Property(s => s.Diem).HasConversion(score).HasMaxLength(48);
            builder.Entity<QuyenResult>().Property(s => s.Diem).HasConversion(score).HasMaxLength(48);
            builder.Entity<QuyenResult>().Property(s => s.DiemTru).HasConversion(score).HasMaxLength(48);
            // Giữ đủ độ chính xác khi hai lần sửa điểm sát nhau.
            builder.Entity<QuyenJudgeScore>().Property(s => s.CapNhatLuc).HasConversion(t => t.Ticks, ticks => new DateTime(ticks));
            builder.Entity<QuyenResult>().Property(s => s.CapNhatLuc).HasConversion(t => t.Ticks, ticks => new DateTime(ticks));
        }

        // QuyenJudgeScore/QuyenLuotHoanThanh/QuyenResult trước đây chỉ có
        // field Guid thường, không có khoá ngoại thật — DB không chặn được
        // EventId/AthleteId/TeamId sai hoặc trỏ vào bản ghi đã xoá. Dùng
        // Restrict (không phải Cascade): đây là dữ liệu điểm/kết quả thi
        // đấu THẬT, có giá trị lưu trữ độc lập — xoá nhầm 1 VĐV/nội dung
        // đã có điểm không nên ÂM THẦM xoá luôn điểm số theo, phải chặn
        // lại và báo rõ (đã thêm kiểm tra tương ứng ở EventsController/
        // DashboardAthletesController/DashboardTeamsController).
        foreach (var t in new[] { typeof(QuyenJudgeScore), typeof(QuyenLuotHoanThanh), typeof(QuyenResult) })
        {
            builder.Entity(t).HasOne(typeof(CompetitionEvent)).WithMany()
                .HasForeignKey("EventId").OnDelete(DeleteBehavior.Restrict);
            builder.Entity(t).HasOne(typeof(Athlete)).WithMany()
                .HasForeignKey("AthleteId").OnDelete(DeleteBehavior.Restrict);
            builder.Entity(t).HasOne(typeof(Team)).WithMany()
                .HasForeignKey("TeamId").OnDelete(DeleteBehavior.Restrict);
        }

        // MatchLiveSnapshot.Id CHÍNH LÀ Match.Id (xem comment trong Model)
        // — quan hệ 1-1 dùng chung khoá chính. Khác QuyenResult ở trên:
        // đây thuần là bản sao lưu/cache trạng thái sống, không có giá trị
        // độc lập gì khi Match gốc không còn — Cascade là đúng, xoá Match
        // (VD lúc bốc thăm lại 1 nội dung) tự dọn theo, không để rác lại.
        builder.Entity<MatchLiveSnapshot>()
            .HasOne<Match>()
            .WithOne()
            .HasForeignKey<MatchLiveSnapshot>(s => s.Id)
            .OnDelete(DeleteBehavior.Cascade);

        // 1 trận có NHIỀU dòng nhật ký (khác MatchLiveSnapshot ở trên —
        // đó là 1-1) — Cascade y hệt lý do trên, xoá Match thì dọn theo
        // nhật ký của nó, không để rác lại. Đánh index theo MatchId vì
        // truy vấn chính (màn "Xem lại") luôn lọc theo đúng 1 MatchId,
        // không có index sẽ phải quét toàn bảng khi giải đấu đã tích luỹ
        // hàng chục nghìn dòng log qua nhiều trận.
        builder.Entity<MatchLogEntryRecord>()
            .HasOne<Match>()
            .WithMany()
            .HasForeignKey(l => l.MatchId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.Entity<MatchLogEntryRecord>()
            .HasIndex(l => l.MatchId);

        // Quyền không có 1 entity "gốc" ổn định để làm quan hệ 1-1 như
        // Match ở trên (xem comment trong Model) — chỉ cần CourtId làm
        // khoá chính thẳng, không có FK nào để cascade theo.
        builder.Entity<QuyenLiveSnapshot>()
            .HasKey(s => s.CourtId);

        // Y hệt QuyenLiveSnapshot ở trên — CourtId ("c1", "c2"...) làm
        // khoá chính thẳng, không có Court entity nào trong DB để tham
        // chiếu (sân được sinh động theo Tournament.SoSan, xem
        // courts.ts phía frontend).
        builder.Entity<CourtSettings>()
            .HasKey(s => s.CourtId);
    }
}
