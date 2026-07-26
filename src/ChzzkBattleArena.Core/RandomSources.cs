using System.Security.Cryptography;

namespace ChzzkBattleArena.Core;

public interface IArenaRandomSource
{
    int Next(int minimumInclusive, int maximumExclusive);
}

public interface IArenaRandomFactory
{
    int CreateSeed();
    IArenaRandomSource Create(int seed);
}

public sealed class DefaultArenaRandomFactory : IArenaRandomFactory
{
    public int CreateSeed() => RandomNumberGenerator.GetInt32(int.MaxValue);

    public IArenaRandomSource Create(int seed) => new SystemArenaRandomSource(seed);

    private sealed class SystemArenaRandomSource(int seed) : IArenaRandomSource
    {
        private readonly Random _random = new(seed);

        public int Next(int minimumInclusive, int maximumExclusive) =>
            _random.Next(minimumInclusive, maximumExclusive);
    }
}
