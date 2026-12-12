using BalambGarden.Engine.Sensing;

namespace BalambGarden.Engine.Census;

/// <summary>Where a map read reads: one estate, and which side of its front door. The two sides
/// are different maps (the yard's beds, the house's pots), read by different code paths.</summary>
public sealed record RoomSide(EstateKey Estate, bool Inside);
