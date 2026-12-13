using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace RitualHelper
{
    internal static class LeagueProvider
    {
        private static readonly HttpClient Http = CreateHttpClient();

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.Add("User-Agent", "RitualHelper-GameHelper-Plugin");
            return client;
        }
        private static readonly object Gate = new();
        private static readonly List<string> leagues = new();
        private static bool isLoading;
        private static bool hasLoaded;
        private static string currentLeague = string.Empty;

        public static IReadOnlyList<string> Leagues
        {
            get { lock (Gate) return leagues; }
        }

        public static bool IsLoading => isLoading;

        /// <summary>Current softcore challenge league as reported by poe2scout (empty until loaded).</summary>
        public static string CurrentLeague => currentLeague;

        public static void EnsureLoaded()
        {
            lock (Gate)
            {
                if (hasLoaded || isLoading) return;
                isLoading = true;
            }

            Task.Run(LoadAsync);
        }

        public static void ForceReload()
        {
            lock (Gate)
            {
                hasLoaded = false;
                leagues.Clear();
                if (isLoading) return;
                isLoading = true;
            }

            Task.Run(LoadAsync);
        }

        private static async Task LoadAsync()
        {
            var fetched = new List<string>();
            var current = new List<string>();
            try
            {
                var json = await Http.GetStringAsync("https://api.poe2scout.com/poe2/Leagues").ConfigureAwait(false);
                var root = JToken.Parse(json);
                var arr = root as JArray ?? root["value"] as JArray ?? root["Value"] as JArray;
                if (arr != null)
                {
                    foreach (var league in arr)
                    {
                        var name = league["Value"]?.ToString();
                        if (string.IsNullOrWhiteSpace(name))
                            continue;

                        if (league["IsCurrent"]?.Value<bool?>() == true)
                            current.Add(name);
                        else
                            fetched.Add(name);
                    }
                }
            }
            catch { }

            // Current leagues go to the top of the dropdown.
            fetched.InsertRange(0, current);

            lock (Gate)
            {
                currentLeague = current.Find(n => !n.StartsWith("HC ", StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
                leagues.Clear();
                if (fetched.Count > 0)
                    leagues.AddRange(fetched);
                hasLoaded = true;
                isLoading = false;
            }
        }
    }
}
