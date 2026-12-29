namespace nb;

/// <summary>
/// The engine settings a provider entry carries. Resolved whole, at startup and on every
/// provider or model switch, so a switch can't follow some and forget others (#11, #15).
/// A null Temperature or PresencePenalty means the entry sets none, and none is sent.
/// </summary>
public sealed record EntrySettings(
    int MaxContextTokens,
    int MaxOutputTokens,
    float? Temperature,
    float? PresencePenalty,
    bool ApplyPatchStyle);
