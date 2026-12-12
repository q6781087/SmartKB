namespace SmartKB.Abstractions.Chat;

/// <summary>引用出处（落库到 ChatMessage.CitationsJson）</summary>
public record Citation(
    long ChunkId,
    long DocumentId,
    string FileName,
    int Seq,
    string? Title,
    string Excerpt,
    float Score);
