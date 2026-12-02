using System.Collections.Generic;
using IngameScript;

namespace SHEPHERD.Tests
{
    // The game's MyProductionBlock.InsertQueueItem: units for the blueprint already at `at` join that entry; an append
    // (-1 or past the end) joins a last entry of the same blueprint; anything else is a new entry.
    static class GameQueue
    {
        public static void Insert(List<QueueEntry> queue, string blueprint, double amount, int at)
        {
            if (at >= 0 && at < queue.Count && queue[at].Blueprint == blueprint)
                queue[at] = new QueueEntry { Blueprint = blueprint, Amount = queue[at].Amount + amount };
            else if (queue.Count > 0 && (at < 0 || at >= queue.Count) && queue[queue.Count - 1].Blueprint == blueprint)
                queue[queue.Count - 1] = new QueueEntry { Blueprint = blueprint, Amount = queue[queue.Count - 1].Amount + amount };
            else
                queue.Insert(at < 0 || at > queue.Count ? queue.Count : at, new QueueEntry { Blueprint = blueprint, Amount = amount });
        }
    }
}
