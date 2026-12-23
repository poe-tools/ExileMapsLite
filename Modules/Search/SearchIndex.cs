using System.Diagnostics;
using System.Text;

namespace ExileMapsLite;

internal sealed class SearchIndex
{
    static readonly string[] StateText = ["hidden", "locked", "unlocked", "visited"];

    public int Count;
    public int Version;
    public bool IsComplete => complete;
    public int[] Offset = [0];
    public byte[] Field = [];
    public string[] Text = [];
    public byte[] Unread = [];
    public bool[] Listed = [];
    public string[] ContentCol = [];
    public string[] ModCol = [];

    byte[][] nodeField = [];
    string[][] nodeText = [];
    string[] nodeContent = [];
    string[] nodeMods = [];
    int[] fingerprint = [];
    int cursor;
    bool dirty;
    bool complete;
    long builtVersion = -1;
    long builtSources;
    int builtLocks = -1;
    int builtReward = -1;
    int builtCount = -1;
    readonly Dictionary<string, string> pretty = [];
    readonly SearchSink sink = new();
    readonly List<(byte Field, string Text)> scratch = [];

    public void Clear()
    {
        Count = 0;
        Offset = [0];
        Field = [];
        Text = [];
        Unread = [];
        Listed = [];
        ContentCol = [];
        ModCol = [];
        nodeField = [];
        nodeText = [];
        nodeContent = [];
        nodeMods = [];
        fingerprint = [];
        cursor = 0;
        dirty = false;
        complete = false;
        builtVersion = -1;
        builtSources = 0;
        builtLocks = -1;
        builtReward = -1;
        builtCount = -1;
        Version++;
    }

    public bool Build(ExileMapsLite host, long version, StaticAtlas st, DynAtlas dy, IReadOnlyList<ISearchSource> sources, string[] rewards, bool[] rewardRead, long budgetTicks, int rewardRevision = 0)
    {
        if (version == 0 || st.Count == 0)
        {
            if (Count != 0 || builtVersion != -1)
                Clear();
            return false;
        }

        long sourceSum = sources.Count;
        for (int s = 0; s < sources.Count; s++)
            sourceSum = (sourceSum * 31 + sources[s].SearchRevision) * 31 + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(sources[s]);

        if (version != builtVersion || sourceSum != builtSources || host.locks.Revision != builtLocks || rewardRevision != builtReward || st.Count != builtCount)
        {
            builtVersion = version;
            builtSources = sourceSum;
            builtLocks = host.locks.Revision;
            builtReward = rewardRevision;
            builtCount = st.Count;
            cursor = 0;
            complete = false;
            Grow(st.Count);
        }
        else if (complete)
            return true;

        long start = Stopwatch.GetTimestamp();
        int n = st.Count;
        while (cursor < n)
        {
            IndexNode(host, st, dy, sources, rewards, rewardRead, cursor, sourceSum);
            cursor++;
            if ((cursor & 15) == 0 && Stopwatch.GetTimestamp() - start > budgetTicks)
                break;
        }

        if (cursor < n)
            return false;

        if (dirty || Count != n)
            Compact(n);
        complete = true;
        Version++;
        return true;
    }

    void Grow(int n)
    {
        if (nodeText.Length >= n)
            return;
        Array.Resize(ref Unread, Math.Max(n, nodeText.Length * 2));
        Array.Resize(ref Listed, Math.Max(n, nodeText.Length * 2));
        int cap = Math.Max(n, nodeText.Length * 2);
        Array.Resize(ref nodeField, cap);
        Array.Resize(ref nodeText, cap);
        Array.Resize(ref nodeContent, cap);
        Array.Resize(ref nodeMods, cap);
        Array.Resize(ref fingerprint, cap);
    }

    void IndexNode(ExileMapsLite host, StaticAtlas st, DynAtlas dy, IReadOnlyList<ISearchSource> sources, string[] rewards, bool[] rewardRead, int i, long sourceSum)
    {
        bool listed = (st.Flags[i] & NodeFlag.HasPos) != 0 && (st.Flags[i] & (NodeFlag.Ghost | NodeFlag.Dead)) == 0;
        bool known = i < dy.Count;
        bool locked = listed && host.locks.IsLocked(i);
        string reward = i < rewards.Length && i < rewardRead.Length && rewardRead[i] ? rewards[i] : null;
        bool rewardUnread = !(i < rewardRead.Length && rewardRead[i]);
        bool seen = known && (dy.Flags[i] & (NodeFlag.Live | NodeFlag.FromDisk)) != 0;

        var h = new HashCode();
        h.Add(listed);
        h.Add(known);
        h.Add(seen);
        h.Add(locked);
        h.Add(sourceSum);
        h.Add(reward);
        h.Add(rewardUnread);
        h.Add(st.Name[i]);
        h.Add(st.BiomeId[i]);
        if (known && listed)
        {
            h.Add(dy.State[i]);
            h.Add(dy.RawFlags[i]);
            h.Add(dy.ModFp[i]);
            for (int k = dy.ContentOffset[i]; k < dy.ContentOffset[i + 1]; k++)
                h.Add(dy.ContentId[k]);
            for (int k = dy.StatOffset[i]; k < dy.StatOffset[i + 1]; k++)
            {
                h.Add(dy.StatId[k]);
                h.Add(dy.StatValue[k]);
            }
        }
        int fp = h.ToHashCode() | 1;
        if (fingerprint[i] == fp && nodeText[i] != null)
        {
            RefreshFlags(i, listed, known, seen, dy, rewardUnread, sources);
            return;
        }

        scratch.Clear();
        if (listed)
        {
            scratch.Add((SearchField.Map, st.Name[i] ?? ""));
            string biome = Pretty(st.BiomeId[i]);
            if (!string.IsNullOrEmpty(biome))
                scratch.Add((SearchField.Biome, biome));
            if (known)
            {
                for (int k = dy.ContentOffset[i]; k < dy.ContentOffset[i + 1]; k++)
                {
                    int id = dy.ContentId[k];
                    if (id < ContentNames.ById.Length)
                    {
                        string c = Pretty(ContentNames.ById[id]);
                        if (!string.IsNullOrEmpty(c))
                            scratch.Add((SearchField.Content, c));
                    }
                }
                if ((dy.RawFlags[i] & 4) != 0)
                    scratch.Add((SearchField.Content, (dy.RawFlags[i] & NodeFlag.RawCleansed) != 0 ? "Cleansed" : "Corruption"));
                if ((dy.RawFlags[i] & 8) != 0)
                    scratch.Add((SearchField.Content, "Corruption Nexus"));
                for (int k = dy.StatOffset[i]; k < dy.StatOffset[i + 1]; k++)
                {
                    string m = host.ModText(dy.StatId[k], dy.StatValue[k]);
                    if (!string.IsNullOrEmpty(m))
                        scratch.Add((SearchField.Mod, m));
                }
                int state = dy.State[i];
                if (seen && state < StateText.Length)
                    scratch.Add((SearchField.State, StateText[state]));
            }
            if (!string.IsNullOrEmpty(reward))
                scratch.Add((SearchField.Reward, reward));
            if (locked)
                scratch.Add((SearchField.State, "quest locked"));
            for (int s = 0; s < sources.Count; s++)
            {
                sink.Items.Clear();
                sources[s].AddSearchText(i, sink);
                scratch.AddRange(sink.Items);
            }
        }

        var f = new byte[scratch.Count];
        var t = new string[scratch.Count];
        for (int k = 0; k < scratch.Count; k++)
        {
            f[k] = scratch[k].Field;
            t[k] = scratch[k].Text;
        }
        nodeField[i] = f;
        nodeText[i] = t;
        nodeContent[i] = JoinColumn(f, t, ", ", SearchField.Content, SearchField.Reward, SearchField.Unit);
        nodeMods[i] = JoinColumn(f, t, "\n", SearchField.Mod, SearchField.Mod, SearchField.Mod);
        fingerprint[i] = fp;
        dirty = true;
        RefreshFlags(i, listed, known, seen, dy, rewardUnread, sources);
    }

    string JoinColumn(byte[] fields, string[] texts, string separator, byte a, byte b, byte c)
    {
        columnBuilder.Clear();
        for (int k = 0; k < texts.Length; k++)
        {
            byte f = fields[k];
            if (f != a && f != b && f != c)
                continue;
            if (columnBuilder.Length > 0)
                columnBuilder.Append(separator);
            if (f == SearchField.Reward)
                columnBuilder.Append("Reward: ");
            columnBuilder.Append(texts[k]);
        }
        return columnBuilder.Length == 0 ? "" : columnBuilder.ToString();
    }

    public bool HasField(int i, byte field)
    {
        if ((uint)i >= (uint)Count)
            return false;
        for (int k = Offset[i]; k < Offset[i + 1]; k++)
            if (Field[k] == field)
                return true;
        return false;
    }

    void RefreshFlags(int i, bool listed, bool known, bool seen, DynAtlas dy, bool rewardUnread, IReadOnlyList<ISearchSource> sources)
    {
        byte u = 0;
        if (!known || !seen || dy.ModFp[i] == 0)
            u |= 1;
        if (rewardUnread)
            u |= 2;
        for (int s = 0; s < sources.Count; s++)
            if (sources[s].SearchUnread(i))
            {
                u |= 4;
                break;
            }
        Unread[i] = u;
        Listed[i] = listed;
    }

    void Compact(int n)
    {
        int total = 0;
        for (int i = 0; i < n; i++)
            total += nodeText[i].Length;

        var offset = new int[n + 1];
        var field = new byte[total];
        var text = new string[total];
        int p = 0;
        for (int i = 0; i < n; i++)
        {
            offset[i] = p;
            var f = nodeField[i];
            var t = nodeText[i];
            for (int k = 0; k < t.Length; k++)
            {
                field[p] = f[k];
                text[p] = t[k];
                p++;
            }
        }
        offset[n] = p;

        var contentCol = new string[n];
        var modCol = new string[n];
        Array.Copy(nodeContent, contentCol, n);
        Array.Copy(nodeMods, modCol, n);
        ContentCol = contentCol;
        ModCol = modCol;
        Offset = offset;
        Field = field;
        Text = text;
        Count = n;
        dirty = false;
    }

    internal string Pretty(string id)
    {
        if (string.IsNullOrEmpty(id))
            return null;
        if (pretty.TryGetValue(id, out var cached))
            return cached;
        var sb = new StringBuilder(id.Length + 4);
        for (int i = 0; i < id.Length; i++)
        {
            char c = id[i];
            if (c == '_')
            {
                if (sb.Length > 0 && sb[^1] != ' ')
                    sb.Append(' ');
            }
            else
            {
                if (i > 0 && char.IsUpper(c) && char.IsLower(id[i - 1]))
                    sb.Append(' ');
                sb.Append(c);
            }
        }
        var result = sb.ToString().Trim();
        pretty[id] = result;
        return result;
    }
    #region Query

    const int MaxTerms = 8;
    const int MaxWord = 64;

    readonly List<int> hits = [];
    readonly StringBuilder columnBuilder = new();
    bool[] poolMark = [];
    Comparison<int> compare;
    DynAtlas sortDy;
    int[] sortSteps;

    internal static SearchTerm[] Parse(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return [];
        var list = new List<SearchTerm>(MaxTerms);
        int n = query.Length;
        int i = 0;
        while (i < n && list.Count < MaxTerms)
        {
            while (i < n && char.IsWhiteSpace(query[i]))
                i++;
            if (i >= n)
                break;
            byte field = SearchField.Any;
            int start = i;
            while (i < n && !char.IsWhiteSpace(query[i]) && query[i] != '"')
                i++;
            if (i < n && query[i] == '"' && i > start && query[i - 1] == ':')
            {
                byte f = SearchField.Parse(query[start..(i - 1)]);
                if (f != SearchField.Any)
                    field = f;
                else
                    i = start;
            }
            else if (i < n && query[i] == '"')
                i = start;

            string word;
            if (i < n && query[i] == '"')
            {
                int close = query.IndexOf('"', i + 1);
                int end = close < 0 ? n : close;
                word = query[(i + 1)..end].Trim();
                i = close < 0 ? n : close + 1;
            }
            else
            {
                int ws = i = start;
                while (i < n && !char.IsWhiteSpace(query[i]))
                    i++;
                string token = query[ws..i];
                word = token;
                int colon = token.IndexOf(':');
                if (colon > 0)
                {
                    byte f = SearchField.Parse(token[..colon]);
                    if (f != SearchField.Any)
                    {
                        field = f;
                        word = token[(colon + 1)..];
                    }
                }
            }
            if (word.Length == 0 && field == SearchField.Any)
                continue;
            if (word.Length > MaxWord)
                word = word[..MaxWord];
            list.Add(new SearchTerm(field, word));
        }
        return list.ToArray();
    }

    static int UnreadMask(byte field) => field switch
    {
        SearchField.Content or SearchField.Mod or SearchField.State => 1,
        SearchField.Reward => 2,
        SearchField.Unit or SearchField.Power => 4,
        SearchField.Any => 7,
        _ => 0,
    };

    int FirstMatch(SearchTerm term, int start, int end, bool skipMap)
    {
        for (int k = start; k < end; k++)
        {
            byte f = Field[k];
            if (term.Field != SearchField.Any && f != term.Field)
                continue;
            if (skipMap && f == SearchField.Map)
                continue;
            if (f == SearchField.State ? WordStartMatch(Text[k], term.Word) : Text[k].IndexOf(term.Word, StringComparison.OrdinalIgnoreCase) >= 0)
                return k;
        }
        return -1;
    }

    static bool WordStartMatch(string text, string word)
    {
        int at = 0;
        while ((at = text.IndexOf(word, at, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            if (at == 0 || text[at - 1] == ' ')
                return true;
            at++;
        }
        return false;
    }

    string NameOf(int i) => Offset[i] < Offset[i + 1] && Field[Offset[i]] == SearchField.Map ? Text[Offset[i]] : "";

    int CompareNodes(int a, int b)
    {
        bool va = a < sortDy.Count && sortDy.State[a] == (byte)NodeState.Visited;
        bool vb = b < sortDy.Count && sortDy.State[b] == (byte)NodeState.Visited;
        if (va != vb)
            return va ? 1 : -1;
        int sa = sortSteps != null && a < sortSteps.Length && sortSteps[a] >= 0 ? sortSteps[a] : int.MaxValue;
        int sb = sortSteps != null && b < sortSteps.Length && sortSteps[b] >= 0 ? sortSteps[b] : int.MaxValue;
        if (sa != sb)
            return sa < sb ? -1 : 1;
        int c = string.Compare(NameOf(a), NameOf(b), StringComparison.OrdinalIgnoreCase);
        return c != 0 ? c : a.CompareTo(b);
    }

    internal void Filter(SearchTerm[] terms, bool hideCompleted, bool showUnread, DynAtlas dy, int[] steps, SearchResults into)
    {
        into.Count = 0;
        into.UnreadPool = 0;
        if (terms == null || Count == 0 || dy == null)
            return;

        if (poolMark.Length < Count)
            poolMark = new bool[Math.Max(Count, poolMark.Length * 2)];
        hits.Clear();
        for (int i = 0; i < Count; i++)
        {
            if (!Listed[i])
                continue;
            if (hideCompleted && i < dy.Count && dy.State[i] == (byte)NodeState.Visited)
                continue;
            int start = Offset[i];
            int end = Offset[i + 1];
            int unread = Unread[i];
            bool all = true;
            bool rescue = true;
            for (int t = 0; t < terms.Length; t++)
            {
                if (FirstMatch(terms[t], start, end, false) >= 0)
                    continue;
                all = false;
                if ((unread & UnreadMask(terms[t].Field)) == 0)
                {
                    rescue = false;
                    break;
                }
            }
            if (all)
            {
                poolMark[i] = false;
                hits.Add(i);
            }
            else if (rescue)
            {
                into.UnreadPool++;
                if (showUnread)
                {
                    poolMark[i] = true;
                    hits.Add(i);
                }
            }
        }

        sortDy = dy;
        sortSteps = steps;
        compare ??= CompareNodes;
        hits.Sort(compare);
        sortDy = null;
        sortSteps = null;

        int n = hits.Count;
        if (into.Ids.Length < n)
        {
            int cap = Math.Max(n, into.Ids.Length * 2);
            into.Ids = new int[cap];
            into.Pool = new bool[cap];
        }
        for (int r = 0; r < n; r++)
        {
            int id = hits[r];
            into.Ids[r] = id;
            into.Pool[r] = poolMark[id];
        }
        into.Count = n;
    }

    #endregion
}

#region Query types

internal readonly record struct SearchTerm(byte Field, string Word);

internal sealed class SearchResults
{
    public int[] Ids = [];
    public bool[] Pool = [];
    public int Count;
    public int UnreadPool;
}

#endregion
