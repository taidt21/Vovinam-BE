using System.Globalization;
using System.Text;
using ClosedXML.Excel;

namespace VovinamApi.Services;

public sealed class VectorDrawWorkbook
{
    public sealed record Group(int Key, string Name, string School);
    public sealed record Unit(string Code, string Name, string School);
    public sealed record Event(string Code, string Name, string Gender, bool Team, int GroupKey, int Count, string OriginalName, string Sheet, string SourceRow);
    public sealed record Member(int Position, string Name, string Sheet, string SourceRow);
    public sealed record Turn(string Code, string EventCode, string UnitCode, int Position, int Count,
        string Sheet, string SourceRow, string OriginalUnit, List<Member> Members);

    public Dictionary<int, Group> Groups { get; } = [];
    public Dictionary<string, Unit> Units { get; } = [];
    public Dictionary<string, Event> Events { get; } = [];
    public Dictionary<string, Turn> Turns { get; } = [];
    public List<string> Errors { get; } = [];
    public List<string> Warnings { get; } = [];
    public List<string[]> Schedule { get; } = [];
    public List<string[]> Notes { get; } = [];

    // Preserve Vietnamese accents; normalize Unicode, case, and whitespace only.
    public static string NormalizeName(string name) => string.Join(" ",
        name.Normalize(NormalizationForm.FormC).Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries))
        .ToUpperInvariant().Normalize(NormalizationForm.FormC);

    // Identity is scoped to the registered group, not inferred from birth year.
    public static (string Unit, int Group, string Name) Identity(Turn turn, Member member, Event ev) =>
        (turn.UnitCode, ev.GroupKey, NormalizeName(member.Name));

    public int AthleteCount => Turns.Values.Where(t=>Events.ContainsKey(t.EventCode))
        .SelectMany(t=>t.Members.Select(m=>Identity(t,m,Events[t.EventCode]))).Distinct().Count();

    public static VectorDrawWorkbook Read(Stream input)
    {
        using var book = new XLWorkbook(input);
        var data = new VectorDrawWorkbook();
        data.Parse(book);
        return data;
    }

    private void Parse(XLWorkbook book)
    {
        IXLWorksheet? Sheet(string name) => book.Worksheets.FirstOrDefault(s => string.Equals(s.Name,name,StringComparison.OrdinalIgnoreCase));
        var guide = Sheet("HUONG_DAN");
        if (guide == null || !guide.RowsUsed().Any(r =>
            r.Cell(1).GetString().Trim() == "schema_version" && r.Cell(2).GetString().Trim() == "VECTOR_DRAW_V1"))
            Errors.Add("HUONG_DAN: thiếu schema_version = VECTOR_DRAW_V1.");

        void Rows(string sheet, string[] required, Action<string, Func<string, string>> visit)
        {
            var ws = Sheet(sheet);
            if (ws == null) { Errors.Add($"Thiếu sheet {sheet}."); return; }
            var cols = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in ws.Row(1).CellsUsed())
                if (!cols.TryAdd(c.GetString().Trim(), c.Address.ColumnNumber)) Errors.Add($"{sheet}, dòng 1: trùng cột {c.GetString()}.");
            var missing = required.Where(k => !cols.ContainsKey(k)).ToArray();
            if (missing.Length > 0) { Errors.Add($"{sheet}, dòng 1: thiếu cột {string.Join(", ", missing)}."); return; }
            foreach (var r in ws.RowsUsed().Where(r => r.RowNumber() > 1))
            {
                var where = $"{sheet}, dòng {r.RowNumber()}";
                string Get(string k) => cols.TryGetValue(k, out var c) ? r.Cell(c).GetString().Trim() : "";
                try { visit(where, Get); }
                catch (InvalidDataException ex) { Errors.Add($"{where}: {ex.Message}"); }
            }
        }
        static string Need(string v, string field) => v.Length > 0 ? v : throw new InvalidDataException($"Trống {field}.");
        static int GroupKey(string v) => int.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : throw new InvalidDataException("Nhóm tuổi phải là số nguyên.");
        static int Int(string v, string field) =>
            int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0
                ? n : throw new InvalidDataException($"{field} phải là số nguyên dương.");
        static void Add<K,V>(Dictionary<K,V> map, K key, V value) where K : notnull
        {
            if (!map.TryAdd(key,value)) throw new InvalidDataException($"Trùng khóa {key}.");
        }
        Rows("NHOM_TUOI", ["Nhóm tuổi","Tên nhóm","CapHoc"], (_,v) => {
            var key = GroupKey(v("Nhóm tuổi"));
            Add(Groups,key,new(key,Need(v("Tên nhóm"),"Tên nhóm"),v("CapHoc")));
        });
        Rows("DON_VI", ["MaDonVi","TenDonVi"], (_,v) => {
            var k = Need(v("MaDonVi"),"MaDonVi"); Add(Units,k,new(k,Need(v("TenDonVi"),"TenDonVi"),v("CapHoc")));
        });
        Rows("NOI_DUNG", ["MaNoiDung","Tên nội dung","Loại","Giới tính","Hình thức thi","Nhóm tuổi","SoThanhVien","Hạng cân","Thời gian tham chiếu"], (_,v) => {
            var k = Need(v("MaNoiDung"),"MaNoiDung");
            var group = GroupKey(v("Nhóm tuổi"));
            var count = Int(v("SoThanhVien"),"SoThanhVien");
            var team = v("Hình thức thi").ToLowerInvariant() switch {
                "đồng đội" => true, "cá nhân" => false, _ => throw new InvalidDataException("Hình thức thi không hợp lệ.") };
            var gender = v("Giới tính").ToLowerInvariant();
            if (v("Loại").ToLowerInvariant() != "quyền" || gender is not ("nam" or "nữ" or "hỗn hợp") || !Groups.ContainsKey(group) || (!team && count != 1))
                throw new InvalidDataException($"Nội dung {k}: kiểm tra loại, giới tính, nhóm và số thành viên.");
            Add(Events,k,new(k,Need(v("Tên nội dung"),"Tên nội dung"),gender,team,group,count,v("TenNoiDungGoc"),v("SheetNguon"),v("DongNguon")));
        });
        var slots = new HashSet<(string,int)>();
        var locations = new Dictionary<string,string>();
        Rows("LUOT_THI", ["MaLuotThi","MaNoiDung","MaDonVi","STTBocTham","SoThanhVien"], (where,v) => {
            var k = Need(v("MaLuotThi"),"MaLuotThi");
            var ev = v("MaNoiDung"); var unit = v("MaDonVi"); var pos = Int(v("STTBocTham"),"STTBocTham");
            var count = Int(v("SoThanhVien"),"SoThanhVien");
            if (!Events.TryGetValue(ev,out var e) || !Units.ContainsKey(unit)) throw new InvalidDataException($"Lượt {k}: mã nội dung hoặc đơn vị không tồn tại.");
            if (count != e.Count) throw new InvalidDataException($"Lượt {k}: SoThanhVien khác nội dung.");
            if (!slots.Add((ev,pos))) throw new InvalidDataException($"Trùng STT {pos} trong {ev}.");
            Add(Turns,k,new(k,ev,unit,pos,count,v("SheetNguon"),v("DongNguon"),v("TenDonViGoc"),[]));
            locations[k] = where;
        });
        var positions = new HashSet<(string,int)>();
        Rows("THANH_VIEN", ["MaLuotThi","STTThanhVien","HoTen"], (_,v) => {
            var k=v("MaLuotThi"); var pos=Int(v("STTThanhVien"),"STTThanhVien");
            if (!Turns.TryGetValue(k,out var turn)) throw new InvalidDataException($"Không tìm thấy lượt {k}.");
            if (!positions.Add((k,pos))) throw new InvalidDataException($"Trùng STT thành viên {pos} của {k}.");
            turn.Members.Add(new(pos,Need(v("HoTen"),"HoTen"),v("SheetNguon"),v("DongNguon")));
        });
        foreach (var t in Turns.Values)
        {
            t.Members.Sort((a,b) => a.Position.CompareTo(b.Position));
            if (t.Members.Count != t.Count) Errors.Add($"{locations[t.Code]}: {t.Code} có {t.Members.Count}/{t.Count} thành viên.");
        }
        foreach (var g in Turns.Values.GroupBy(t=>t.EventCode))
            if (g.Max(t=>t.Position) != g.Count()) Warnings.Add($"{g.Key}: STT có khoảng trống, giữ nguyên STT trong file.");
        var allMembers=Turns.Values.SelectMany(t=>t.Members.Select(m=>(t.UnitCode,m.Name,t.EventCode,t.Code,Events[t.EventCode].Gender,Events[t.EventCode].GroupKey)));
        foreach (var g in allMembers.GroupBy(x=>(x.UnitCode,x.GroupKey,Name:NormalizeName(x.Name))))
        {
            var label=$"{g.Key.UnitCode} / nhóm {Groups[g.Key.GroupKey].Name} / {g.First().Name}";
            if (g.Any(x=>x.Gender=="nam") && g.Any(x=>x.Gender=="nữ"))
                Errors.Add($"{label}: có đăng ký nội dung Nam và Nữ, cần xác minh trước khi gộp.");
            // The live scoring key is EventId + AthleteId + TeamId; two slots of
            // the same athlete in one event cannot be safely represented by this schema.
            foreach (var sameEvent in g.GroupBy(x=>x.EventCode).Where(x=>x.Count()>1))
                Errors.Add($"{label}: xuất hiện nhiều lần trong nội dung {sameEvent.Key}; cần đối chiếu đội hình trước khi gộp.");
        }
        foreach (var (sheet, list) in new[] { ("LICH_THI",Schedule), ("CAN_XAC_MINH",Notes) })
            if (Sheet(sheet) is IXLWorksheet ws && ws.LastColumnUsed()!=null)
                foreach (var r in ws.RowsUsed()) list.Add(r.Cells(1,ws.LastColumnUsed()!.ColumnNumber()).Select(c=>c.GetString()).ToArray());
        if (Turns.Count == 0) Errors.Add("LUOT_THI: không có lượt hợp lệ.");
    }
}
