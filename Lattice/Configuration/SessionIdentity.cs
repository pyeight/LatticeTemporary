using System.Text;

namespace Lattice.Configuration;

public sealed class SessionIdentity
{
    public string Application { get; set; } = string.Empty;

    public string Game { get; set; } = string.Empty;

    public string GameVersion { get; set; } = string.Empty;

    public string Mod { get; set; } = string.Empty;

    public string ModVersion { get; set; } = string.Empty;

    public ulong Fingerprint
    {
        get
        {
            const ulong Offset = 14695981039346656037;
            const ulong Prime  = 1099511628211;

            var hash = Offset;

            foreach (var part in new[] { Application, Game, GameVersion, Mod, ModVersion })
            {
                foreach (var b in Encoding.UTF8.GetBytes(part.ToLowerInvariant()))
                {
                    hash ^= b;
                    hash *= Prime;
                }

                hash ^= (byte)'|';
                hash *= Prime;
            }

            return hash;
        }
    }

    public IdentityMatch Compare(SessionIdentity other)
    {
        if (!Equal(Application, other.Application)) return IdentityMatch.DifferentApplication;
        if (!Equal(Game, other.Game)) return IdentityMatch.DifferentGame;
        if (!Equal(GameVersion, other.GameVersion)) return IdentityMatch.DifferentGameVersion;
        if (!Equal(Mod, other.Mod)) return IdentityMatch.DifferentMod;
        if (!Equal(ModVersion, other.ModVersion)) return IdentityMatch.DifferentModVersion;

        return IdentityMatch.Same;
    }

    public override string ToString()
    {
        var game = string.IsNullOrEmpty(Game) ? "an unnamed game" : Game;
        var mod  = string.IsNullOrEmpty(Mod) ? "no mod" : Mod;

        return $"{game} {GameVersion} with {mod} {ModVersion}".Replace("  ", " ").Trim();
    }

    private static bool Equal(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

public enum IdentityMatch : byte
{
    Same = 0,

    DifferentApplication = 1,

    DifferentGame = 2,

    DifferentGameVersion = 3,

    DifferentMod = 4,

    DifferentModVersion = 5
}