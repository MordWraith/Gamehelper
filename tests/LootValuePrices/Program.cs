using System;
using Newtonsoft.Json.Linq;
using LootValue;

static void Close(double expected, double actual)
{
    if (!double.IsFinite(actual) || Math.Abs(expected - actual) > 1e-8)
        throw new Exception($"Expected {expected}, got {actual}");
}

// In Conquerors, the last "Exalted" row (Greater Exalted Orb) replaced the
// base rate and priced Thane Grannell's Rune of Mastery at 0.5 Ex.
var rates = RatePair.FromNinja(JObject.Parse("""
    {"primary":"divine","rates":{"exalted":316,"chaos":23.61}}
    """)) ?? throw new Exception("Missing divine rates");
Close(23.61, rates.DivChaos);
Close(1, rates.ExchangePrice("exalted", 0.003164, "divine") / rates.ExChaos);
Close(565.64, rates.ExchangePrice("perfect-exalted-orb", 1.79, "divine") / rates.ExChaos);
Close(9.9382, rates.ExchangePrice("greater-exalted-orb", 0.03145, "divine") / rates.ExChaos);
Close(4.97384, rates.ExchangePrice("thane-grannells-rune-of-mastery", 0.01574, "divine") / rates.ExChaos);
Close(1, rates.ToChaos(1, "chaos"));
Close(0, rates.ToChaos(1, "unknown"));

var standard = RatePair.FromNinja(JObject.Parse("""
    {"primary":"exalted","rates":{"divine":0.05,"chaos":0.8333}}
    """)) ?? throw new Exception("Missing exalted rates");
Close(20, standard.DivChaos / standard.ExChaos);
Close(0.8333, standard.ToChaos(1, "exalted"));

var chaos = RatePair.FromNinja(JObject.Parse("""
    {"primary":"chaos","rates":{"divine":0.04,"exalted":12}}
    """)) ?? throw new Exception("Missing chaos rates");
Close(25, chaos.DivChaos);
Close(12, chaos.ToChaos(1, "chaos") / chaos.ExChaos);
if (RatePair.FromNinja(JObject.Parse("""{"primary":"divine","rates":{"exalted":0,"chaos":24}}""")) != null ||
    RatePair.FromNinja(JObject.Parse("""{"primary":"divine","rates":{"exalted":316}}""")) != null)
    throw new Exception("Accepted an invalid exchange rate");

var scout = rates.WithScoutPrices(JArray.Parse("""
    [
      {"ApiId":"exalted","Text":"Exalted Orb","CurrentPrice":0.070026934},
      {"ApiId":"divine","Text":"Divine Orb","CurrentPrice":24.451824},
      {"ApiId":"perfect-exalted-orb","Text":"Perfect Exalted Orb","CurrentPrice":43.70399},
      {"Text":"Greater Exalted Orb","CurrentPrice":0.7792243}
    ]
    """));
Close(24.451824, scout.DivChaos);
Close(6.75783478, 0.47323045 / scout.ExChaos);
Close(0.1, scout.WithScoutPrices(JArray.Parse("""[{"Text":"Exalted Orb","CurrentPrice":0.1}]""")).ExChaos);

Console.WriteLine("LootValue currency conversion checks passed.");
