using System.Collections.ObjectModel;

namespace MessageLink.Presentation.Services;

public static class CollectionReordering
{
    /// <summary>Makes <paramref name="listed"/> show what is wanted, in its order, touching only what differs: a row that is
    /// still wanted stays the object it was, so a list bound to it keeps those rows drawn and the reader's place. Rows are
    /// looked up rather than searched for, so a filter typed over a long list costs one pass over it.</summary>
    /// <param name="shows">What a listed row shows; the same value for a wanted one it can stand for.</param>
    /// <param name="wants">What a wanted one asks a row to show. Two may ask for the same, and get a row each.</param>
    /// <param name="make">The row for a wanted one not listed yet.</param>
    public static void Match<TRow, TWanted, TKey>(ObservableCollection<TRow> listed, IReadOnlyList<TWanted> wanted,
        Func<TRow, TKey> shows, Func<TWanted, TKey> wants, Func<TWanted, TRow> make) where TKey : notnull
    {
        var same = EqualityComparer<TKey>.Default;
        var rows = listed.Select(shows).ToList();
        var asked = wanted.Select(wants).ToArray();
        // Earlier content arrives after everything listed, so most calls find it all here and only add.
        var kept = 0;
        while (kept < rows.Count && kept < asked.Length && same.Equals(rows[kept], asked[kept])) kept++;
        var missing = new Dictionary<TKey, int>();
        foreach (var key in asked.Skip(kept)) missing[key] = missing.GetValueOrDefault(key) + 1;
        // How many rows after the kept ones show each: each is still wanted, and none is left over.
        var spare = new Dictionary<TKey, int>();
        for (var at = rows.Count - 1; at >= kept; at--)
        {
            var key = rows[at];
            if (missing.GetValueOrDefault(key) > spare.GetValueOrDefault(key)) { spare[key] = spare.GetValueOrDefault(key) + 1; continue; }
            rows.RemoveAt(at); listed.RemoveAt(at);
        }
        for (var at = kept; at < asked.Length; at++)
        {
            var key = asked[at];
            var row = default(TRow);
            var listedLater = spare.GetValueOrDefault(key) > 0;
            if (listedLater)
            {
                spare[key]--;
                if (same.Equals(rows[at], key)) continue;
                // From the end, where a list turned over has the next one.
                var found = rows.FindLastIndex(shown => same.Equals(shown, key));
                row = listed[found];
                rows.RemoveAt(found); listed.RemoveAt(found);
            }
            rows.Insert(at, key); listed.Insert(at, listedLater ? row! : make(wanted[at]));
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
