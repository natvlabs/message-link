using System.Collections.ObjectModel;

namespace MessageLink.Presentation.Services;

public static class CollectionReordering
{
    /// <summary>Makes <paramref name="listed"/> show what is wanted, in its order, touching only what differs: a row that is
    /// still wanted stays the object it was, so a list bound to it keeps those rows drawn and the reader's place.</summary>
    /// <param name="same">Whether a listed row already shows a wanted one.</param>
    /// <param name="make">The row for a wanted one not listed yet.</param>
    public static void Match<TRow, TWanted>(ObservableCollection<TRow> listed, IReadOnlyList<TWanted> wanted,
        Func<TRow, TWanted, bool> same, Func<TWanted, TRow> make)
    {
        // Earlier content arrives after everything listed, so most calls end here with only rows to add.
        var kept = 0;
        while (kept < listed.Count && kept < wanted.Count && same(listed[kept], wanted[kept])) kept++;
        // Walked back together: a row that went leaves the others in their order, so each is found where the last one was
        // and only a row that is gone, or a list in another order, is looked for all through.
        var next = wanted.Count - 1;
        for (var at = listed.Count - 1; at >= kept; at--)
        {
            if (next >= kept && same(listed[at], wanted[next])) { next--; continue; }
            var wants = kept;
            while (wants < wanted.Count && !same(listed[at], wanted[wants])) wants++;
            if (wants == wanted.Count) listed.RemoveAt(at);
        }
        for (var at = kept; at < wanted.Count; at++)
        {
            var found = at;
            while (found < listed.Count && !same(listed[found], wanted[at])) found++;
            if (found == at && found < listed.Count) continue;
            var row = found < listed.Count ? listed[found] : make(wanted[at]);
            if (found < listed.Count) listed.RemoveAt(found);
            listed.Insert(at, row);
        }
    }

    // A single row moving down should not remove/reinsert every intervening row.
    public static bool TrySingleMove<T>(ObservableCollection<T> current, IReadOnlyList<T> desired)
    {
        if (current.Count != desired.Count) return false;
        var comparer=EqualityComparer<T>.Default;
        var first=0;
        while(first<current.Count && comparer.Equals(current[first],desired[first])) first++;
        if(first==current.Count) return true;
        var from=current.IndexOf(desired[first]);
        var to=-1;
        for(var i=first+1;i<desired.Count;i++) if(comparer.Equals(desired[i],current[first])) {to=i;break;}
        // Whether moving one row would produce the wanted order, walked rather than materialized: index i of the moved
        // list maps back to an index of this one. A rebuild tries up to two candidate moves, so copying the list for each would add up.
        bool Matches(int source,int destination)
        {
            if(source<0 || destination<0) return false;
            for(var i=0;i<desired.Count;i++)
            {
                int origin;
                if(i==destination) origin=source;
                else if(source<destination) origin=i<source?i:i<=destination?i+1:i;
                else origin=i<destination?i:i<=source?i-1:i;
                if(!comparer.Equals(current[origin],desired[i])) return false;
            }
            return true;
        }
        if(Matches(from,first)) {current.Move(from,first);return true;}
        if(Matches(first,to)) {current.Move(first,to);return true;}
        return false;
    }
}
