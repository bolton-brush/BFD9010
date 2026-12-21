using System.Globalization;
using System.Text;

namespace BFD9010.Scanner.OI3D;

/// <summary>
/// Minimal reader/writer for the binary PLY meshes written by the OI3D post-processing
/// (float x/y/z, optional uchar colour properties, triangle faces as "list uchar int").
/// </summary>
public sealed class PlyMesh
{
    private readonly byte[] _raw;
    private readonly int _headerLength;
    private readonly int _stride;
    private readonly int _xOffset, _yOffset, _zOffset;

    public int VertexCount { get; }
    public int FaceCount { get; }
    public float[] X { get; }
    public float[] Y { get; }
    public float[] Z { get; }
    /// <summary>Vertex indices, three per face.</summary>
    public int[] Faces { get; }

    private PlyMesh(byte[] raw, int headerLength, int stride, int xo, int yo, int zo, int vertexCount, int faceCount)
    {
        _raw = raw; _headerLength = headerLength; _stride = stride;
        _xOffset = xo; _yOffset = yo; _zOffset = zo;
        VertexCount = vertexCount; FaceCount = faceCount;
        X = new float[vertexCount]; Y = new float[vertexCount]; Z = new float[vertexCount];
        Faces = new int[faceCount * 3];
    }

    public static PlyMesh Read(string path) => Parse(File.ReadAllBytes(path));

    public static PlyMesh Parse(byte[] bytes)
    {
        byte[] marker = Encoding.ASCII.GetBytes("end_header\n");
        int end = IndexOf(bytes, marker);
        if (end < 0) throw new InvalidDataException("PLY header not found");
        int headerLength = end + marker.Length;
        string header = Encoding.ASCII.GetString(bytes, 0, headerLength);
        if (!header.Contains("binary_little_endian", StringComparison.Ordinal))
            throw new InvalidDataException("Only binary_little_endian PLY is supported");

        string section = string.Empty;
        int vertexCount = 0, faceCount = 0, stride = 0, xo = -1, yo = -1, zo = -1;
        foreach (string rawLine in header.Split('\n'))
        {
            string[] t = rawLine.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (t.Length == 0) continue;
            if (t[0] == "element" && t.Length >= 3)
            {
                section = t[1];
                if (section == "vertex") vertexCount = int.Parse(t[2], CultureInfo.InvariantCulture);
                if (section == "face") faceCount = int.Parse(t[2], CultureInfo.InvariantCulture);
            }
            else if (t[0] == "property" && section == "vertex" && t.Length >= 3)
            {
                if ((t[2] is "x" or "y" or "z") && t[1] != "float")
                    throw new InvalidDataException("Vertex coordinates must be float");
                if (t[2] == "x") xo = stride;
                if (t[2] == "y") yo = stride;
                if (t[2] == "z") zo = stride;
                stride += TypeSize(t[1]);
            }
            else if (t[0] == "property" && section == "face")
            {
                if (!(t.Length >= 4 && t[1] == "list" && t[2] == "uchar" && t[3] == "int"))
                    throw new InvalidDataException("Face property must be 'list uchar int'");
            }
        }
        if (xo < 0 || yo < 0 || zo < 0) throw new InvalidDataException("x/y/z vertex properties not found");

        var mesh = new PlyMesh(bytes, headerLength, stride, xo, yo, zo, vertexCount, faceCount);
        int p = headerLength;
        for (int i = 0; i < vertexCount; i++)
        {
            mesh.X[i] = BitConverter.ToSingle(bytes, p + xo);
            mesh.Y[i] = BitConverter.ToSingle(bytes, p + yo);
            mesh.Z[i] = BitConverter.ToSingle(bytes, p + zo);
            p += stride;
        }
        for (int f = 0; f < faceCount; f++)
        {
            if (bytes[p] != 3) throw new InvalidDataException($"Face {f} is not a triangle");
            p++;
            for (int k = 0; k < 3; k++)
            {
                int index = BitConverter.ToInt32(bytes, p);
                if (index < 0 || index >= vertexCount) throw new InvalidDataException($"Face {f} has an invalid vertex index");
                mesh.Faces[f * 3 + k] = index;
                p += 4;
            }
        }
        if (p != bytes.Length) throw new InvalidDataException($"Unexpected {bytes.Length - p} trailing bytes");
        return mesh;
    }

    /// <summary>
    /// Transforms the vertices into the frame OI3D uses when it saves a model.
    /// Rotations were measured exactly on OI3D-saved files (residual about 1e-6 mm); x/z bounding-box centring is
    /// confirmed; for CO the y centring is confirmed. For Upper/Lower the y placement (lowest point at +0.4597 mm,
    /// highest point at -0.4349 mm) was fitted on one sample and is not a confirmed rule.
    /// </summary>
    public void ApplyFrame(OI3DFrame frame)
    {
        if (frame == OI3DFrame.Scanner || VertexCount == 0) return;
        for (int i = 0; i < VertexCount; i++)
        {
            float x = X[i], y = Y[i], z = Z[i];
            if (frame == OI3DFrame.Upper) { X[i] = x; Y[i] = -z; Z[i] = y; }
            else { X[i] = -x; Y[i] = z; Z[i] = y; }   // Lower and CO share the same rotation
        }
        float minX = X.Min(), maxX = X.Max(), minY = Y.Min(), maxY = Y.Max(), minZ = Z.Min(), maxZ = Z.Max();
        double cx = (minX + maxX) / 2.0, cz = (minZ + maxZ) / 2.0;
        double dy = frame switch
        {
            OI3DFrame.Upper => 0.4597 - minY,
            OI3DFrame.Lower => -0.4349 - maxY,
            _ => -(minY + maxY) / 2.0,
        };
        for (int i = 0; i < VertexCount; i++)
        {
            X[i] = (float)(X[i] - cx);
            Y[i] = (float)(Y[i] + dy);
            Z[i] = (float)(Z[i] - cz);
        }
    }

    /// <summary>
    /// Writes the PLY with the current coordinates; colours, faces and the original header are kept byte-for-byte.
    /// Each metadata entry is added as a "comment key: value" header line after the format line.
    /// </summary>
    public byte[] ToPly(IEnumerable<KeyValuePair<string, string>>? metadata = null)
    {
        byte[] header = _raw.AsSpan(0, _headerLength).ToArray();
        var comments = new StringBuilder();
        foreach (KeyValuePair<string, string> kv in metadata ?? Array.Empty<KeyValuePair<string, string>>())
        {
            comments.Append("comment ").Append(CommentText(kv.Key)).Append(": ").Append(CommentText(kv.Value)).Append('\n');
        }
        if (comments.Length > 0)
        {
            int formatEnd = Array.IndexOf(header, (byte)'\n', Array.IndexOf(header, (byte)'\n') + 1) + 1;   // after "ply" and "format ..."
            byte[] extra = Encoding.ASCII.GetBytes(comments.ToString());
            header = header.Take(formatEnd).Concat(extra).Concat(header.Skip(formatEnd)).ToArray();
        }

        byte[] output = new byte[header.Length + _raw.Length - _headerLength];
        header.CopyTo(output, 0);
        _raw.AsSpan(_headerLength).CopyTo(output.AsSpan(header.Length));
        int p = header.Length;
        for (int i = 0; i < VertexCount; i++)
        {
            BitConverter.TryWriteBytes(output.AsSpan(p + _xOffset, 4), X[i]);
            BitConverter.TryWriteBytes(output.AsSpan(p + _yOffset, 4), Y[i]);
            BitConverter.TryWriteBytes(output.AsSpan(p + _zOffset, 4), Z[i]);
            p += _stride;
        }
        return output;
    }

    // PLY header lines are ASCII and end at the newline: keep printable ASCII only.
    private static string CommentText(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char ch in text) sb.Append(ch >= 0x20 && ch < 0x7F ? ch : '_');
        return sb.ToString().Trim();
    }

    /// <summary>Binary STL (geometry only; per-vertex colours are dropped).</summary>
    public byte[] ToBinaryStl(string headerText = "BFD9010 OI3D scan")
    {
        using var ms = new MemoryStream(84 + FaceCount * 50);
        using (var w = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            byte[] header = new byte[80];
            byte[] text = Encoding.ASCII.GetBytes(headerText);
            Array.Copy(text, header, Math.Min(80, text.Length));
            if (header[0] == (byte)'s') header[0] = (byte)'S';   // binary STL must not start with "solid"
            w.Write(header);
            w.Write((uint)FaceCount);
            for (int f = 0; f < FaceCount; f++)
            {
                int a = Faces[f * 3], b = Faces[f * 3 + 1], c = Faces[f * 3 + 2];
                double ux = X[b] - X[a], uy = Y[b] - Y[a], uz = Z[b] - Z[a];
                double vx = X[c] - X[a], vy = Y[c] - Y[a], vz = Z[c] - Z[a];
                double nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx;
                double len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                if (len > 0) { nx /= len; ny /= len; nz /= len; }
                w.Write((float)nx); w.Write((float)ny); w.Write((float)nz);
                w.Write(X[a]); w.Write(Y[a]); w.Write(Z[a]);
                w.Write(X[b]); w.Write(Y[b]); w.Write(Z[b]);
                w.Write(X[c]); w.Write(Y[c]); w.Write(Z[c]);
                w.Write((ushort)0);
            }
        }
        return ms.ToArray();
    }

    private static int TypeSize(string type) => type switch
    {
        "char" or "uchar" or "int8" or "uint8" => 1,
        "short" or "ushort" or "int16" or "uint16" => 2,
        "int" or "uint" or "float" or "int32" or "uint32" or "float32" => 4,
        "double" or "float64" => 8,
        _ => throw new InvalidDataException($"Unknown PLY property type '{type}'"),
    };

    private static int IndexOf(byte[] haystack, byte[] needle)
    {
        int limit = Math.Min(haystack.Length - needle.Length, 65536);
        for (int i = 0; i <= limit; i++)
        {
            int k = 0;
            while (k < needle.Length && haystack[i + k] == needle[k]) k++;
            if (k == needle.Length) return i;
        }
        return -1;
    }
}
