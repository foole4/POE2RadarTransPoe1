using System.Security.Cryptography;
using POE2Radar.Core.Game;

namespace POE2Radar.Core.Pathfinding;

public sealed partial class Poe1Exploration
{
    // Positions, not a percentage: a changed sight radius can be replayed.
    readonly string? directory;
    readonly HashSet<int> recorded = [];
    string key = "";
    bool dirty, diskError, resumed;
    long nextSave;

    public Poe1Exploration(string? directory = null) => this.directory = directory;

    void OpenHistory(Poe1Live.Frame frame, Poe2Live.TerrainData map)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(System.Text.Encoding.UTF8.GetBytes(frame.Code));
        if (frame.InstanceId is int id && frame.AreaHash is uint areaHash)
        {
            hash.AppendData(BitConverter.GetBytes(id));
            hash.AppendData(BitConverter.GetBytes(areaHash));
        }
        hash.AppendData(BitConverter.GetBytes(map.Width));
        hash.AppendData(BitConverter.GetBytes(map.Height));
        hash.AppendData(frame.PackedTerrain.Length > 0 ? frame.PackedTerrain : map.Walkable);
        key = Convert.ToHexString(hash.GetHashAndReset());
        resumed = diskError = dirty = false;
        nextSave = Environment.TickCount64 + 2000;
        if (directory == null) return;
        string file = System.IO.Path.Combine(directory,key+".bin");
        try
        {
            if (!File.Exists(file)) return;
            using var reader = new BinaryReader(File.OpenRead(file));
            int count = reader.ReadInt32();
            if (count < 0 || count > map.Walkable.Length || reader.BaseStream.Length != 4L+count*4L)
                throw new InvalidDataException();
            for (int i = 0; i < count; i++)
            {
                int pos = reader.ReadInt32();
                if ((uint)pos >= map.Walkable.Length || map.Walkable[pos] == 0) throw new InvalidDataException();
                if (recorded.Add(pos)) history.Add(pos);
            }
            resumed = history.Count > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            history.Clear();
            recorded.Clear();
            diskError = true;
        }
    }

    void SaveHistory()
    {
        if (!dirty || directory == null || key.Length == 0) return;
        nextSave = Environment.TickCount64 + 2000;
        try
        {
            Directory.CreateDirectory(directory);
            string file = System.IO.Path.Combine(directory,key+".bin");
            using (var writer = new BinaryWriter(File.Create(file+".tmp")))
            {
                writer.Write(history.Count);
                foreach (int pos in history) writer.Write(pos);
            }
            File.Move(file+".tmp",file,true);
            dirty = diskError = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { diskError = true; }
    }
}
