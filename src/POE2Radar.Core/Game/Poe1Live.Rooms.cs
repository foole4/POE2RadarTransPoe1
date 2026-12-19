namespace POE2Radar.Core.Game;

public sealed partial class Poe1Live
{
    public sealed record RoomHint(int VectorOffset, int Graph, string Name, int MinX, int MinY, int MaxX, int MaxY);
    IReadOnlyList<RoomHint> rooms = [];

    // The outer vector offset is unknown. Require a terrain resource and valid bounds.
    string ReadRoomName(nint definition)
    {
        static bool Valid(string value) => value.StartsWith("Metadata/Terrain/", StringComparison.OrdinalIgnoreCase)
            && value.EndsWith(".arm", StringComparison.OrdinalIgnoreCase) && value.All(c => c is >= ' ' and <= '~');
        foreach (var address in new[] { Ptr(definition+8), definition+8, Ptr(definition), definition })
        {
            if (address < 0x10000) continue;
            var wide = Text(address, 256);
            if (Valid(wide)) return wide;
            var bytes = new byte[256];
            int length = read(address, bytes);
            if (length <= 0) continue;
            int end = Array.IndexOf(bytes,(byte)0,0,length);
            if (end <= 0) continue;
            var narrow = System.Text.Encoding.UTF8.GetString(bytes,0,end);
            if (Valid(narrow)) return narrow;
        }
        return "";
    }
    IReadOnlyList<RoomHint> FindRooms(ReadOnlySpan<byte> areaData, int width, int height)
    {
        var found = new List<RoomHint>();
        int remaining = 512;
        for (int offset = 0; offset + 24 <= dimensionsOffset && offset + 24 <= areaData.Length; offset += 8)
        {
            long first = BitConverter.ToInt64(areaData[offset..]);
            long end = BitConverter.ToInt64(areaData[(offset + 8)..]);
            long cap = BitConverter.ToInt64(areaData[(offset + 16)..]);
            if (first < 0x10000 || first >= 0x7FFFFFFFFFFF || end <= first || cap < end ||
                cap > first + 4096 || (end-first)%8 != 0 || end-first > 8*64) continue;
            var pointers = new byte[end-first];
            if (read((nint)first, pointers) != pointers.Length) continue;
            // Check the first inline graph as well as pointers in the vector.
            for (int i = -8; i < pointers.Length; i += 8)
            {
                long graph = i < 0 ? first : BitConverter.ToInt64(pointers, i);
                if (graph < 0x10000 || graph >= 0x7FFFFFFFFFFF || graph%8 != 0) continue;
                if (--remaining < 0) return found;
                var vector = (nint)graph + 0x58;
                nint start = Ptr(vector), stop = Ptr(vector+8);
                const int stride = 0x38;
                if (start == 0 || stop <= start || stop-start > 1024*stride ||
                    (stop-start)%stride != 0 || Ptr(vector+16) < stop) continue;
                var data = new byte[(int)(stop-start)];
                if (read(start, data) != data.Length) continue;
                for (int j = 0; j < data.Length; j += stride)
                {
                    int x = BitConverter.ToInt32(data,j+8), y = BitConverter.ToInt32(data,j+12);
                    int right = BitConverter.ToInt32(data,j+16), bottom = BitConverter.ToInt32(data,j+20);
                    if (x < 0 || y < 0 || right <= x || bottom <= y || right > width || bottom > height) continue;
                    long definition = BitConverter.ToInt64(data,j);
                    if (definition < 0x10000 || definition >= 0x7FFFFFFFFFFF) continue;
                    if (--remaining < 0) return found;
                    var name = ReadRoomName((nint)definition);
                    if (name.Length == 0) continue;
                    found.Add(new(offset,i/8,name,x,y,right,bottom));
                }
            }
        }
        return found;
    }
}
