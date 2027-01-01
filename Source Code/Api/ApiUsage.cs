using System;
using System.IO;
using System.Text.Json;

namespace PlayVault
{
    // Method: a running count of the YouTube API credits (Google calls them "quota units") this app has spent today. YouTube counts per request:
    //         a read costs 1 unit; anything that changes something (add / remove / move a video, create / delete a playlist) costs 50. Google gives a
    //         project 10,000 units a DAY by default, and the day resets at midnight Pacific time (it is not a monthly allowance). The Data API has no
    //         call that reports the remaining quota, so this is a tally of what PlayVault itself has sent; other programs using the same Google
    //         project are not seen. Every window shares the tally through usage.json.
    // Outputs: Used (units so far today), Limit, and the Changed event when the tally moves.
    internal static class ApiUsage
    {
        public const int Limit = 10000;
        private static readonly object Gate = new object();
        public static event Action Changed;

        private sealed class Tally { public string Day { get; set; } = ""; public int Units { get; set; } }

        // today's date in Pacific time, because that is when Google's quota day starts over
        private static string Today()
        {
            try { return TimeZoneInfo.ConvertTime(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time")).ToString("yyyy-MM-dd"); }
            catch { return DateTime.UtcNow.AddHours(-8).ToString("yyyy-MM-dd"); }
        }

        private static Tally Load()
        {
            var t = Store.Load<Tally>("usage.json");
            if (t.Day != Today()) { t.Day = Today(); t.Units = 0; }
            return t;
        }

        public static int Used { get { lock (Gate) return Load().Units; } }

        public static void Add(int units)
        {
            lock (Gate)
            {
                var t = Load();
                t.Units += units;
                Store.Save("usage.json", t);
            }
            Changed?.Invoke();
        }
    }
}
