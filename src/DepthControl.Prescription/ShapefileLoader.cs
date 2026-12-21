using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO.Esri;
using NetTopologySuite.IO.Esri.Dbf;
using NetTopologySuite.IO.Esri.Dbf.Fields;
using NetTopologySuite.IO.Esri.Shapefiles.Readers;

namespace DepthControl.Prescription;

public static class ShapefileLoader
{
    static ShapefileLoader()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        // The C++/CLI projection library also runs under dotnet/testhost, whose EXE can live elsewhere.
        NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "ijwhost.dll"));
    }

    public static IReadOnlyList<string> ReadFields(string path)
    {
        using var reader = Open(path);
        return NumericFields(reader).Select(f => f.Name).ToArray();
    }

    public static PrescriptionMap Load(string path, string field, bool centimeters, bool assumeWgs84 = false)
    {
        using var reader = Open(path);
        var depth = NumericFields(reader).SingleOrDefault(f => f.Name == field)
            ?? throw new InvalidDataException($"找不到数值型播深字段 {field}。");

        // Consent applies strictly to missing metadata. Never override an unreadable or unknown CRS.
        string? wkt = null;
        string prj = Path.ChangeExtension(path, ".prj");
        if (File.Exists(prj))
        {
            wkt = File.ReadAllText(prj).Trim();
            if (wkt.Length == 0) throw new InvalidDataException(".prj 坐标系文件为空。");
        }
        else if (!assumeWgs84)
        {
            throw new InvalidDataException("缺少 .prj，请确认处方图采用 WGS84 经纬度。");
        }

        bool demo = MatchesDemo(path);
        var projection = new MapProjection(wkt, reader.BoundingBox.Centre);
        return new PrescriptionMap(projection, ReadZones(reader, depth, centimeters), demo);
    }

    // The supplied sample stays preview/simulator-only when copied or renamed.
    private static bool MatchesDemo(string path)
    {
        using var geometry = typeof(ShapefileLoader).Assembly.GetManifestResourceStream("DepthDemo.shp")
            ?? throw new InvalidDataException("发布包缺少演示图识别数据。");
        if (new FileInfo(path).Length != geometry.Length) return false;
        byte[] expected = new byte[geometry.Length];
        geometry.ReadExactly(expected);
        return expected.AsSpan().SequenceEqual(File.ReadAllBytes(path));
    }

    public static PrescriptionMap Demo()
    {
        static Polygon Strip(double left, double right) => new(new LinearRing(
            [new(left, -7), new(left, 7), new(right, 7), new(right, -7), new(left, -7)]));

        var projection = new MapProjection(null, new Coordinate(115.25, 36.5), localLayer: true);
        return new PrescriptionMap(projection, [("A", 30, Strip(-15, 0)), ("B", 50, Strip(0, 15))], isDemo: true);
    }

    private static ShapefileReader Open(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".shp", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择 .shp 面图层。");
        foreach (var extension in new[] { ".shp", ".shx", ".dbf" })
        {
            if (!File.Exists(Path.ChangeExtension(path, extension)))
                throw new InvalidDataException($"缺少同名 {extension} 文件。");
        }

        var reader = Shapefile.OpenRead(path, new ShapefileReaderOptions
        {
            Encoding = ReadEncoding(path),
            GeometryBuilderMode = GeometryBuilderMode.Strict
        });
        try
        {
            if (reader is not ShapefilePolygonReader)
                throw new InvalidDataException("处方图必须是面图层。");
            if (new FileInfo(Path.ChangeExtension(path, ".shx")).Length != 100 + 8L * reader.RecordCount)
                throw new InvalidDataException(".shx 与 .dbf 记录数不匹配。");
            return reader;
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    private static Encoding? ReadEncoding(string path)
    {
        string cpg = Path.ChangeExtension(path, ".cpg");
        if (!File.Exists(cpg)) return null; // Let the DBF language driver select the encoding.
        string name = File.ReadAllText(cpg).Trim();
        if (name.StartsWith("ANSI ", StringComparison.OrdinalIgnoreCase))
            name = name[5..].Trim();
        try
        {
            return int.TryParse(name, out int codePage) && codePage > 0
                ? Encoding.GetEncoding(codePage)
                : Encoding.GetEncoding(name);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException($"不支持的 .cpg 字符编码 {name}。", ex);
        }
    }

    private static DbfField[] NumericFields(ShapefileReader reader)
    {
        var fields = Enumerable.Range(0, reader.Fields.Count).Select(i => reader.Fields[i])
            .Where(f => f.FieldType is DbfType.Numeric or DbfType.Float).ToArray();
        if (fields.Any(f => string.IsNullOrWhiteSpace(f.Name) || f.Name.Contains('\uFFFD')) ||
            fields.Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != fields.Length)
            throw new InvalidDataException("播深字段名称无效或重复，请检查 .dbf 和 .cpg 编码。");
        return fields;
    }

    private static IEnumerable<(string, double?, Polygon)> ReadZones(
        ShapefileReader reader, DbfField field, bool centimeters)
    {
        int record = 0;
        while (reader.Read(out bool deleted))
        {
            record++;
            if (deleted || reader.Geometry == null || reader.Geometry.IsEmpty) continue;
            string id = record.ToString(CultureInfo.InvariantCulture);
            double value = field.IsNull ? double.NaN :
                Convert.ToDouble(field.Value, CultureInfo.InvariantCulture) * (centimeters ? 10 : 1);
            double? depth = double.IsFinite(value) && value >= 0 ? value : null;
            for (int i = 0; i < reader.Geometry.NumGeometries; ++i)
            {
                if (reader.Geometry.GetGeometryN(i) is not Polygon part)
                    throw new InvalidDataException($"分区 {id} 不是面。");
                yield return (id, depth, part);
            }
        }

        if (record != reader.RecordCount)
            throw new InvalidDataException(".shp 与 .dbf 记录数不匹配。");
    }
}
