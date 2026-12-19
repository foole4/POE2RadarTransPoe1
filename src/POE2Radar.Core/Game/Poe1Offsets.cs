namespace POE2Radar.Core.Game;

/// <summary>Steam x64. Relative offsets only. UI links observed in one client session.</summary>
public static class Poe1Offsets
{
    public const int Slot = 0x46421C0, Current = 0x10, Area = 0x218, Info = 0xC0, Character = 0x980;

    public static class ItemMods
    {
        public const int Implicit=0xC0, Explicit=0xD8, Enchanted=0xF0;
        public const int Stride=0x38, Definition=0x28;
    }

    public static class Ui
    {
        public const int InGameUi = 0x290, AlternateUi = 0xBE8, Hover = 0x840;
        public const int Ground = 0x728, HoveredLabel = 0x500;
        public const int Children = 0xC0, Parent = 0x1E0;
        public const int Position = 0x144, Size = 0x268;
        // Candidate direct references from two captures of the same Steam session.
        public const int Inventory = 0x668, InventoryAlias = 0x578, Stash = 0x670, GuildStash = 0x678;
        public const int NpcDialog = 0x820, Rewards = 0x830, SkillBar = 0x4C0;
        public const int Purchase = 0x840, Atlas = 0x6A0, World = 0x6D8, Options = 0xBA0, League = 0xE00;
        public const int Item = 0x450;
        public const int GroundChildIndex = 6;
        public const int GroupCount = 2;
        // Candidate layout of visible rows. Accept only when the element and
        // numeric owner also exist in the current UI tree and entity map.
        public const int GroupStride = 72, LabelStride = 32, EntityId = 28;
        public const int VisibleBit = 0x800;
        public const float ReferenceHeight = 1600;
        public const string WorldItem = "Metadata/MiscellaneousObjects/WorldItem";
        // Legacy candidates are not verified offsets for the current client.
        internal static readonly int[] TextCandidates = [0x2F8, 0x358, 0x308, 0x388];
    }
}
