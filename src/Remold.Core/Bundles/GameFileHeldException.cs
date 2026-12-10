using System.IO;

namespace Remold.Core.Bundles;

/// <summary>A game file that is on disk but held open by another process, which for the game's own bundles
/// is the running game. Distinct from every other read failure because nothing about the install has been
/// proved: the holder lets go and the same read answers. So a reader never turns it into "absent", and no
/// memo keeps it as an answer.
///
/// <para>Its message is the sentence a surface shows (<see cref="GameFilesGate.Held"/>). It stays an
/// <see cref="IOException"/>, so a reader that already treats a failed bundle read as the game holding its
/// files keeps doing so.</para></summary>
public sealed class GameFileHeldException : IOException
{
    public GameFileHeldException(string path, IOException inner) : base(GameFilesGate.Held, inner) => Path = path;

    /// <summary>The file that could not be opened.</summary>
    public string Path { get; }

    /// <summary>Whether an open failed because another process holds the file: a sharing violation (32) or a
    /// lock violation (33). The game opens its files with a share mode that denies reading.</summary>
    public static bool IsHeld(IOException e) => (e.HResult & 0xffff) is 32 or 33;
}
