using System;
using System.Collections.Generic;

namespace IngameScript
{
    // Category tokens stay raw: validating them is Category/Routing's job. A RESERVE pool name stays verbatim, since
    // it must match its Custom Data section name exactly.
    public class TagInfo
    {
        public bool HasTag;
        public bool IsStatusLcd;
        public bool IsDebugLcd;
        public bool IsLogLcd;
        public bool IsLight;
        public bool IsOff;
        public bool IsSplit;
        public bool IsMain;
        public bool IsCoop;
        public bool IsDestination;
        public bool IsCatchAll;
        public bool IsReserve;
        public string ReservePool;
        public int Priority;
        public double? Fill; // a fed machine's own fill target, %
        public int StatusScreen;
        public int DebugScreen;
        public int LogScreen;
        public int LightScreen;
        public int Screen; // a stock LCD's
        public readonly List<string> Categories = new List<string>();
        // One per reserve tag, so one block's screens can each show a pool or page; a container takes the last pool.
        public readonly List<ReserveContainer> Levels = new List<ReserveContainer>();
    }

    public static class Tags
    {
        // Shared by every untagged block so the scan allocates nothing for them; callers only read it.
        public static readonly TagInfo None = new TagInfo();

        public static TagInfo Parse(string blockName)
        {
            if (string.IsNullOrEmpty(blockName) || blockName.IndexOf('[') < 0) return None;

            var info = new TagInfo();
            int open, close = -1;
            while ((open = blockName.IndexOf('[', close + 1)) >= 0 && (close = blockName.IndexOf(']', open + 1)) >= 0)
            {
                var inner = blockName.Cut(open + 1, close - open - 1);
                if (!inner.StartsAnyCase("SHEPHERD")) continue;

                // A cockpit or programmable block has several screens; a trailing .N picks one, from 0.
                var whole = inner;
                int screen;
                var dot = inner.LastIndexOf('.');
                if (dot < 0 || !int.TryParse(inner.Cut(dot + 1), out screen) || screen < 0) screen = 0;
                else inner = inner.Cut(0, dot);

                var rest = inner.Cut(8);
                if (rest.Length == 0)
                {
                    info.HasTag = info.IsStatusLcd = true;
                    info.StatusScreen = screen;
                }
                else if (rest[0] == ':')
                {
                    info.HasTag = info.IsDestination = true;
                    info.Screen = screen;
                    // From the whole tag, since a fill's decimals look like a screen number. The parser takes a comma for
                    // a thousands separator, so a decimal comma would fill ten times over.
                    double fill;
                    if (double.TryParse(whole.Cut(9).Replace(',', '.').TrimEnd('%', ' '), out fill)) info.Fill = fill;
                    var payload = rest.Cut(1);
                    // Category tokens never contain ':', so a final ":#N" detaches cleanly; a final segment that isn't
                    // #N stays a category token.
                    var lastColon = payload.LastIndexOf(':');
                    if (lastColon >= 0)
                    {
                        var last = payload.Cut(lastColon + 1).Trim();
                        int priority;
                        if (last.Length > 1 && last[0] == '#' && int.TryParse(last.Cut(1), out priority))
                        {
                            info.Priority = priority;
                            payload = payload.Cut(0, lastColon);
                        }
                    }

                    foreach (var raw in payload.Split(','))
                    {
                        var token = raw.Trim();
                        if (token == "*") info.IsCatchAll = true;
                        else if (token.Length > 0) info.Categories.Push(token);
                    }
                }
                else if (rest[0] == '-')
                {
                    var scope = rest.Cut(1);
                    if (scope.Is("Off")) info.HasTag = info.IsOff = true;
                    else if (scope.Is("Split")) info.HasTag = info.IsSplit = true;
                    else if (scope.Is("Main")) info.HasTag = info.IsMain = true;
                    else if (scope.Is("Coop")) info.HasTag = info.IsCoop = true;
                    else if (scope.Is("DEBUG"))
                    {
                        info.HasTag = info.IsDebugLcd = true;
                        info.DebugScreen = screen;
                    }
                    else if (scope.Is("LOG"))
                    {
                        info.HasTag = info.IsLogLcd = true;
                        info.LogScreen = screen;
                    }
                    else if (scope.Is("LIGHT"))
                    {
                        info.HasTag = info.IsLight = true;
                        info.LightScreen = screen;
                    }
                    else if (scope.StartsAnyCase("RESERVE"))
                    {
                        // Any suffix but ':' (RESERVED, RESERVEX) is a prefix collision, not a reserve tag.
                        var pool = scope.Cut(7);
                        var page = 0;
                        var slash = pool.LastIndexOf('/');
                        if (slash >= 0 && int.TryParse(pool.Cut(slash + 1), out page) && page > 0) pool = pool.Cut(0, slash);
                        else page = 0;
                        if (pool.Length == 0 || pool[0] == ':')
                        {
                            info.HasTag = info.IsReserve = true;
                            info.ReservePool = pool.Length == 0 ? "" : pool.Cut(1);
                            info.Levels.Push(new ReserveContainer { Pool = info.ReservePool, Page = page, Screen = screen });
                        }
                    }
                }
            }
            return info.HasTag ? info : None;
        }
    }
}
