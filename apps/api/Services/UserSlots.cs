using System.Collections.Concurrent;

// Caps how many operations one user may run at the same time.
public sealed class UserSlots(int max)
{
  private readonly ConcurrentDictionary<long, int> _used = new();

  public bool TryEnter(long userId)
  {
    var entered = false;
    _used.AddOrUpdate(userId, _ => { entered = true; return 1; }, (_, n) => { entered = n < max; return entered ? n + 1 : n; });
    return entered;
  }

  public void Exit(long userId) => _used.AddOrUpdate(userId, 0, (_, n) => n - 1);
}
