using System.Text;
using SeamlessCoop.Mobs.Bosses;
using Xunit;

namespace SeamlessCoop.ProtocolReplay.Tests;

public sealed class EnemyHealthRulesTests
{
    [Theory]
    [InlineData(false, 150)]
    [InlineData(true, 175)]
    public void AssistChangesTheBasePoolOnceBeforeThePartyBonus(bool boss, int expected)
    {
        var assist = AssistRules.Default with { Enabled = true, EnemyHealth = .5 };
        var bonuses = new EnemyHealthRules(100, 125);
        var multiplier = BossSyncConstants.GetBaseHpMultiplier(boss, 3, bonuses);
        Assert.Equal(expected, assist.PreviewPercent(bonuses, boss, 3));
        Assert.Equal((expected, expected * 2), BossSyncConstants.ScaleLife(100, 50, 100, multiplier));
    }

    [Theory]
    [InlineData(1, 200, 200, 100, 100)]
    [InlineData(2, 1, 199, 101, 299)]
    [InlineData(3, 0, 200, 100, 500)]
    [InlineData(3, 25, 75, 150, 250)]
    [InlineData(6, 200, 0, 1100, 100)]
    public void PreviewMatchesCombatAndPreservesLifeFraction(int players, int regular, int boss, int normalPool, int bossPool)
    {
        var rules = new EnemyHealthRules(regular, boss);
        foreach (bool isBoss in new[] { false, true })
        {
            var percent = isBoss ? bossPool : normalPool;
            Assert.Equal(percent, rules.Percent(isBoss, players));
            double multiplier = BossSyncConstants.GetBaseHpMultiplier(isBoss, players, rules);
            Assert.Equal((percent, percent * 2), BossSyncConstants.ScaleLife(200, 100, 200, multiplier));
            Assert.Equal((0, percent * 2), BossSyncConstants.ScaleLife(200, 0, 200, multiplier));
        }
    }

    [Fact]
    public void OnlyWholePercentagesAndCompleteHostMessagesAreAccepted()
    {
        Assert.True(EnemyHealthRules.TryPercent(" 0％", out var zero));
        Assert.Equal(0, zero);
        Assert.True(EnemyHealthRules.TryPercent("200%", out var max));
        Assert.Equal(200, max);
        foreach (var bad in new[] { "", "-1", "201", "0.5", "20%%", "2 0" })
            Assert.False(EnemyHealthRules.TryPercent(bad, out _));
        var rules = new EnemyHealthRules(0, 200, 2);
        Assert.True(EnemyHealthRules.TryRead(rules.Payload, out var parsed));
        Assert.Equal(rules, parsed);
        foreach (var bad in new[] { "1|200", "0|50|70", "2|200|201", "1|-1|0", "2|20|30|40" })
            Assert.False(EnemyHealthRules.TryRead(bad, out _));
    }

    [Fact]
    public void PreferencesPersistLocallyWithoutRoomRevisionAndFallBackAsAPair()
    {
        var dir = Directory.CreateTempSubdirectory();
        var file = Path.Combine(dir.FullName, "host_health.json");
        try
        {
            Assert.Equal(new EnemyHealthRules(80, 150), HostHealthPreference.Load(file));
            HostHealthPreference.Save(file, new EnemyHealthRules(0, 200, 7));
            Assert.Equal(new EnemyHealthRules(0, 200), HostHealthPreference.Load(file));
            HostHealthPreference.Save(file, new EnemyHealthRules(25, 75, 9));
            Assert.Equal(new EnemyHealthRules(25, 75), HostHealthPreference.Load(file));
            foreach (var bad in new[] { "{", """{"Regular":23}""", """{"Regular":201,"Boss":5}""" })
            {
                File.WriteAllText(file, bad, Encoding.UTF8);
                Assert.Equal(EnemyHealthRules.Default, HostHealthPreference.Load(file));
            }
        }
        finally
        {
            File.Delete(file);
            dir.Delete();
        }
    }
}
