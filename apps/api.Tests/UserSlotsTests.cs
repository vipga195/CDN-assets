using System.Linq;
using System.Threading.Tasks;
using Xunit;

public class UserSlotsTests
{
    [Fact]
    public void TryEnter_LimitsEachUserSeparately()
    {
        var slots = new UserSlots(2);
        Assert.True(slots.TryEnter(1));
        Assert.True(slots.TryEnter(1));
        Assert.False(slots.TryEnter(1));
        Assert.True(slots.TryEnter(2));

        slots.Exit(1);
        Assert.True(slots.TryEnter(1));
        Assert.False(slots.TryEnter(1));
    }

    [Fact]
    public async Task TryEnter_Concurrent_NeverExceedsMax()
    {
        var slots = new UserSlots(2);
        var results = await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => Task.Run(() => slots.TryEnter(1))));
        Assert.Equal(2, results.Count(r => r));
    }
}
