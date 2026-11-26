using AissMultiplayer.World;

using Newtonsoft.Json.Linq;

var failures = 0;

void Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
    failures += ok ? 0 : 1;
}

JObject? DiffOf(string before, string after, WorldRules? rules = null) =>
    SharedDoc.Diff(JObject.Parse(before), JObject.Parse(after), rules ?? WorldRules.Host);

JObject Merge(string baseJson, string theirsJson, string hostJson, out int conflicts, bool force = false, WorldRules? rules = null)
{
    conflicts = 0;
    var host = JObject.Parse(hostJson);
    var patch = DiffOf(baseJson, theirsJson, rules);
    if (patch == null)
    {
        return host;
    }

    foreach (var property in patch.Properties())
    {
        host[property.Name] = JsonPatch.Apply(host[property.Name], (JObject)property.Value, property.Name, rules ?? WorldRules.Host, force, ref conflicts);
    }

    return host;
}

string Ids(JToken list, string key) => string.Join(",", list.Select(e => (string)e[key]!));

// --- accumulators ---------------------------------------------------------------------------
var wallet = Merge("{\"WalletBalance\":1000.0}", "{\"WalletBalance\":900.0}", "{\"WalletBalance\":1050.0}", out var c1);
Check("wallet merges additively (host income + guest purchase)", Math.Abs((double)wallet["WalletBalance"]! - 950.0) < 1e-9 && c1 == 0);

var xp = Merge("{\"FacilityCurrentXp\":3}", "{\"FacilityCurrentXp\":5}", "{\"FacilityCurrentXp\":10}", out _);
Check("integer accumulator stays integer", xp["FacilityCurrentXp"]!.Type == JTokenType.Integer && (int)xp["FacilityCurrentXp"]! == 12);

string Pack(string id, double mb, int batches, string profile = "legacy_rl_bronze") =>
    $"{{\"Id\":\"{id}\",\"ProfileId\":\"{profile}\",\"Stage\":0,\"SourceKind\":0,\"LegacyDomain\":3,\"AmountMb\":{mb.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"BatchCount\":{batches},\"IsUnique\":false}}";
var packs = Merge($"{{\"DatasetPacks\":[{Pack("a", 1, 1)}]}}", $"{{\"DatasetPacks\":[{Pack("a", 2, 2)}]}}", $"{{\"DatasetPacks\":[{Pack("a", 2, 2)}]}}", out var cPacks);
Check("both sides adding to the same dataset pack both count (amount and batch count, no conflict)",
    cPacks == 0 && (double)packs["DatasetPacks"]![0]!["AmountMb"]! == 3.0 && (int)packs["DatasetPacks"]![0]!["BatchCount"]! == 3);
var created = Merge("{\"DatasetPacks\":[]}", $"{{\"DatasetPacks\":[{Pack("guest", 1, 1)}]}}", $"{{\"DatasetPacks\":[{Pack("host", 1, 1)}]}}", out var cCreated);
Check("both sides creating the pack for the same data make one pack holding both amounts (the game's merge identity, not the random id)",
    cCreated == 0 && ((JArray)created["DatasetPacks"]!).Count == 1 && (double)created["DatasetPacks"]![0]!["AmountMb"]! == 2.0 && (int)created["DatasetPacks"]![0]!["BatchCount"]! == 2
    && (string)created["DatasetPacks"]![0]!["Id"]! == "host");
var otherProfile = Merge("{\"DatasetPacks\":[]}", $"{{\"DatasetPacks\":[{Pack("guest", 1, 1, "legacy_vision_bronze")}]}}", $"{{\"DatasetPacks\":[{Pack("host", 1, 1)}]}}", out var cOtherProfile);
Check("packs of different profiles stay apart", cOtherProfile == 0 && ((JArray)otherProfile["DatasetPacks"]!).Count == 2);
var uniqueA = "{\"Id\":\"u1\",\"ProfileId\":\"p\",\"Stage\":0,\"SourceKind\":1,\"LegacyDomain\":3,\"AmountMb\":5.0,\"BatchCount\":1,\"IsUnique\":true}";
var uniqueB = uniqueA.Replace("u1", "u2");
var uniques = Merge("{\"DatasetPacks\":[]}", $"{{\"DatasetPacks\":[{uniqueB}]}}", $"{{\"DatasetPacks\":[{uniqueA}]}}", out var cUnique);
Check("unique packs keep their own identity (never merged)", cUnique == 0 && ((JArray)uniques["DatasetPacks"]!).Count == 2);
var sameBucket = Merge("{\"DatasetBuckets\":[]}", "{\"DatasetBuckets\":[{\"Domain\":3,\"Tier\":0,\"Amount\":1.0}]}", "{\"DatasetBuckets\":[{\"Domain\":3,\"Tier\":0,\"Amount\":1.0}]}", out var cSameBucket);
Check("both sides creating the same dataset bucket add up", cSameBucket == 0 && ((JArray)sameBucket["DatasetBuckets"]!).Count == 1 && (double)sameBucket["DatasetBuckets"]![0]!["Amount"]! == 2.0);

var addOnly = JsonPatch.Diff(JToken.Parse($"[{Pack("a", 1, 1)}]"), JToken.Parse($"[{Pack("a", 3, 2)}]"), "DatasetPacks", WorldRules.Guest);
var setToo = JsonPatch.Diff(JToken.Parse($"[{Pack("a", 1, 1)}]"), JToken.Parse($"[{Pack("a", 3, 2).Replace("\"Stage\":0", "\"Stage\":0,\"NameKey\":\"x\"")}]"), "DatasetPacks", WorldRules.Guest);
var newPack = JsonPatch.Diff(JToken.Parse("[]"), JToken.Parse($"[{Pack("a", 1, 1)}]"), "DatasetPacks", WorldRules.Guest);
Check("a settle difference of only accumulator deltas is recognised as a quantity change (sent, never adopted)",
    JsonPatch.OnlyAdds(JsonPatch.Diff(JToken.Parse("7.0"), JToken.Parse("8.0"), "BronzeDatasetAmount", WorldRules.Guest)) && JsonPatch.OnlyAdds(addOnly)
    && !JsonPatch.OnlyAdds(setToo) && !JsonPatch.OnlyAdds(newPack) && !JsonPatch.OnlyAdds(JsonPatch.Diff(JToken.Parse("1"), JToken.Parse("2"), "Services", WorldRules.Guest)));

var exact = Merge("{\"WalletBalance\":12.345678}", "{\"WalletBalance\":13.1}", "{\"WalletBalance\":12.345678}", out _);
Check("accumulator lands exactly on the sender's value when nothing else changed", (double)exact["WalletBalance"]! == 13.1);

var rounded = Merge("{\"WalletBalance\":0.1}", "{\"WalletBalance\":0.3}", "{\"WalletBalance\":0.2}", out _);
Check("concurrent accumulator result is rounded, not 0.4000000000000001", (double)rounded["WalletBalance"]! == 0.4);

var forcedMissing = Merge("{\"WalletBalance\":1.0}", "{\"WalletBalance\":2.0}", "{}", out var cMissing, force: true);
Check("forced accumulator onto a missing value takes the sender's value", (double)forcedMissing["WalletBalance"]! == 2.0 && cMissing == 0);

// --- guarded sets ---------------------------------------------------------------------------
var phase = Merge("{\"CurrentPhase\":0}", "{\"CurrentPhase\":1}", "{\"CurrentPhase\":2}", out var cPhase);
Check("non-accumulator number: concurrent change is a conflict, host value kept (no 0+1+2=3)", (int)phase["CurrentPhase"]! == 2 && cPhase == 1);

var phaseForced = Merge("{\"CurrentPhase\":0}", "{\"CurrentPhase\":1}", "{\"CurrentPhase\":2}", out var cForced, force: true);
Check("forced (host's own scene) set wins", (int)phaseForced["CurrentPhase"]! == 1 && cForced == 0);

var phaseClean = Merge("{\"CurrentPhase\":0}", "{\"CurrentPhase\":1}", "{\"CurrentPhase\":0}", out var cClean);
Check("non-accumulator number applies when the host still has the old value", (int)phaseClean["CurrentPhase"]! == 1 && cClean == 0);

var nested = Merge("{\"H\":{\"A\":true,\"S\":\"x\",\"N\":{\"k\":1}}}", "{\"H\":{\"A\":false,\"S\":\"y\",\"N\":{\"k\":1}}}", "{\"H\":{\"A\":true,\"S\":\"x\",\"N\":{\"k\":7}}}", out var c8);
Check("nested scalars set, untouched host fields kept", (bool)nested["H"]!["A"]! == false && (string)nested["H"]!["S"]! == "y" && (int)nested["H"]!["N"]!["k"]! == 7 && c8 == 0);

// --- keyed lists ----------------------------------------------------------------------------
var keyed = Merge("{\"J\":[{\"JobId\":\"a\",\"P\":1},{\"JobId\":\"b\",\"P\":1}]}", "{\"J\":[{\"JobId\":\"a\",\"P\":5},{\"JobId\":\"b\",\"P\":1},{\"JobId\":\"c\",\"P\":0}]}",
    "{\"J\":[{\"JobId\":\"a\",\"P\":1},{\"JobId\":\"b\",\"P\":3}]}", out var c2);
Check("keyed list: update + add merged", Ids(keyed["J"]!, "JobId") == "a,b,c" && (int)keyed["J"]![0]!["P"]! == 5 && (int)keyed["J"]![1]!["P"]! == 3 && c2 == 0);

var removeKeyed = Merge("{\"J\":[{\"JobId\":\"a\"},{\"JobId\":\"b\"}]}", "{\"J\":[{\"JobId\":\"b\"}]}", "{\"J\":[{\"JobId\":\"a\"},{\"JobId\":\"b\"},{\"JobId\":\"z\"}]}", out var c3);
Check("keyed removal keeps host additions", Ids(removeKeyed["J"]!, "JobId") == "b,z" && c3 == 0);

var rack1 = "{\"RackId\":\"r1\",\"ProductId\":\"rack\",\"G\":[]}";
var rack1g = "{\"RackId\":\"r1\",\"ProductId\":\"rack\",\"G\":[\"gpuA\"]}";
var rack2 = "{\"RackId\":\"r2\",\"ProductId\":\"rack\",\"G\":[]}";
var racks = Merge($"{{\"R\":[{rack1}]}}", $"{{\"R\":[{rack1g}]}}", $"{{\"R\":[{rack1},{rack2}]}}", out var c9);
Check("racks keyed by RackId, not ProductId: guest install + host new rack", racks["R"]!.Count() == 2 && racks["R"]![0]!["G"]!.Count() == 1 && c9 == 0);

var logs = Merge("{\"ActivityLogs\":[{\"Id\":\"b\"},{\"Id\":\"c\"}]}", "{\"ActivityLogs\":[{\"Id\":\"a\"},{\"Id\":\"b\"},{\"Id\":\"c\"}]}",
    "{\"ActivityLogs\":[{\"Id\":\"b\"},{\"Id\":\"c\"},{\"Id\":\"d\"}]}", out var cLogs);
Check("keyed insert at front stays at front (ActivityLogs Insert(0))", Ids(logs["ActivityLogs"]!, "Id") == "a,b,c,d" && cLogs == 0);

var middle = Merge("{\"Mails\":[{\"id\":\"a\"},{\"id\":\"c\"}]}", "{\"Mails\":[{\"id\":\"a\"},{\"id\":\"b\"},{\"id\":\"c\"}]}",
    "{\"Mails\":[{\"id\":\"a\"},{\"id\":\"c\"}]}", out _);
Check("keyed insert goes after its predecessor", Ids(middle["Mails"]!, "id") == "a,b,c");

var dupIds = Merge("{\"ComputeJobs\":[{\"Id\":\"x\",\"Label\":\"a\"}]}", "{\"ComputeJobs\":[{\"Id\":\"x\",\"Label\":\"b\"}]}",
    "{\"ComputeJobs\":[{\"Id\":\"x\",\"Label\":\"a\"},{\"Id\":\"x\",\"Label\":\"a\"}]}", out _);
Check("duplicate ids on the host collapse when the element is updated", dupIds["ComputeJobs"]!.Count() == 1 && (string)dupIds["ComputeJobs"]![0]!["Label"]! == "b");

var runIds = Merge("{\"ModelRecords\":[{\"RunId\":1,\"ModelName\":\"m\"}]}", "{\"ModelRecords\":[{\"RunId\":1,\"ModelName\":\"m\"},{\"RunId\":2,\"ModelName\":\"n\"}]}",
    "{\"ModelRecords\":[{\"RunId\":1,\"ModelName\":\"m\"},{\"RunId\":3,\"ModelName\":\"o\"}]}", out var cRun);
Check("integer instance ids key a list (ModelRecords.RunId)", runIds["ModelRecords"]!.Count() == 3 && cRun == 0);

var emptyId = DiffOf("{\"ComputeJobs\":[{\"Id\":\"\",\"Label\":\"a\"}]}", "{\"ComputeJobs\":[{\"Id\":\"\",\"Label\":\"b\"}]}");
Check("a configured key with empty ids falls back to multiset", emptyId?["ComputeJobs"]?["m"] != null);

var keyedReorder = DiffOf("{\"Racks\":[{\"RackId\":\"a\"},{\"RackId\":\"b\"}]}", "{\"Racks\":[{\"RackId\":\"b\"},{\"RackId\":\"a\"}]}");
Check("keyed reorder only: no patch", keyedReorder == null);

// --- multisets ------------------------------------------------------------------------------
var box = "{\"ProductIds\":[\"gpu\"],\"Position\":{\"x\":1.0,\"y\":0.0,\"z\":2.0}}";
var moved = "{\"ProductIds\":[\"gpu\"],\"Position\":{\"x\":5.0,\"y\":0.0,\"z\":2.0}}";
var drift = "{\"ProductIds\":[\"gpu\"],\"Position\":{\"x\":1.00004,\"y\":0.0001,\"z\":2.0}}";
var far = "{\"ProductIds\":[\"gpu\"],\"Position\":{\"x\":4.0,\"y\":0.0,\"z\":2.0}}";
var other = "{\"ProductIds\":[\"rack\"],\"Position\":{\"x\":9.0,\"y\":0.0,\"z\":9.0}}";
var move = Merge($"{{\"L\":[{box},{other}]}}", $"{{\"L\":[{moved},{other}]}}", $"{{\"L\":[{drift},{other}]}}", out var c4);
Check("unkeyed move survives float drift without duplicating", move["L"]!.Count() == 2 && move["L"]!.Any(e => (double)e["Position"]!["x"]! == 5.0) && c4 == 0);

var gone = Merge($"{{\"L\":[{box}]}}", "{\"L\":[]}", $"{{\"L\":[{other}]}}", out var c5);
Check("removing an element the host no longer has is a conflict", c5 == 1 && gone["L"]!.Count() == 1);

var bounded = Merge($"{{\"L\":[{box}]}}", "{\"L\":[]}", $"{{\"L\":[{far}]}}", out var cFar);
Check("fuzzy removal is bounded: a same-shape box 3 m away is not deleted", cFar == 1 && bounded["L"]!.Count() == 1);

var stale = Merge($"{{\"L\":[{box}]}}", $"{{\"L\":[{moved}]}}", $"{{\"L\":[{far}]}}", out var cStale);
Check("moving an element the host has elsewhere is a conflict, not a duplicate", cStale == 1 && stale["L"]!.Count() == 1 && (double)stale["L"]![0]!["Position"]!["x"]! == 4.0);

var staleForced = Merge($"{{\"L\":[{box},{other}]}}", $"{{\"L\":[{moved},{other}]}}", $"{{\"L\":[{far},{other}]}}", out var cStaleForced, force: true);
Check("host's own move takes the closest same-content element at any distance", cStaleForced == 0 && staleForced["L"]!.Count() == 2 && staleForced["L"]!.Any(e => (double)e["Position"]!["x"]! == 5.0));

var newBox = Merge("{\"L\":[]}", $"{{\"L\":[{box}]}}", "{\"L\":[]}", out var cNew);
Check("a genuinely new element is still added", cNew == 0 && newBox["L"]!.Count() == 1);

var strings = Merge("{\"U\":[\"a\",\"b\"]}", "{\"U\":[\"a\",\"b\",\"c\"]}", "{\"U\":[\"a\",\"b\",\"d\"]}", out var c6);
Check("string sets union", string.Join(",", strings["U"]!.Select(t => (string)t!).OrderBy(x => x)) == "a,b,c,d" && c6 == 0);

var dup = Merge($"{{\"L\":[{box},{box}]}}", $"{{\"L\":[{box}]}}", $"{{\"L\":[{box},{box}]}}", out var c7);
Check("multiset removes exactly one of two identical items", dup["L"]!.Count() == 1 && c7 == 0);

var reorder = DiffOf($"{{\"L\":[{box},{other}]}}", $"{{\"L\":[{other},{box}]}}");
Check("unkeyed reorder only: no patch", reorder == null);

var setReorder = DiffOf("{\"SettledComputeJobIds\":[\"a\",\"b\"]}", "{\"SettledComputeJobIds\":[\"b\",\"a\"]}");
Check("set-like string list reorder: no patch", setReorder == null);

var positional = DiffOf("{\"AiLab\":{\"EpochCompletedUtcTicks\":[1,2]}}", "{\"AiLab\":{\"EpochCompletedUtcTicks\":[2,1]}}");
Check("numeric arrays stay positional (reorder is a change, sent as a set)", positional?["AiLab"]?["o"]?["EpochCompletedUtcTicks"]?["s"] != null);

var positionalNames = DiffOf("{\"AiLab\":{\"ParameterNames\":[\"a\",\"b\"]}}", "{\"AiLab\":{\"ParameterNames\":[\"b\",\"a\"]}}");
Check("configured positional string arrays keep their order", positionalNames != null);

var driftOnly = DiffOf($"{{\"L\":[{box},{other}]}}", $"{{\"L\":[{other},{drift}]}}");
Check("reordered and drifted element pairs up without a patch", driftOnly == null);

// --- noise tolerance -------------------------------------------------------------------------
var widened = ((double)(float)0.1).ToString("R", System.Globalization.CultureInfo.InvariantCulture);
var f32 = DiffOf("{\"X\":0.1}", "{\"X\":" + widened + "}");
Check("float32 round trip is not a change", f32 == null);

var smallPos = DiffOf("{\"L\":[{\"Position\":{\"x\":1.0,\"y\":2.0,\"z\":3.0}}]}", "{\"L\":[{\"Position\":{\"x\":1.008,\"y\":2.0,\"z\":2.995}}]}");
Check("positions within 1 cm are equal", smallPos == null);

var bigPos = DiffOf("{\"P\":{\"Position\":{\"x\":1.0,\"y\":2.0,\"z\":3.0}}}", "{\"P\":{\"Position\":{\"x\":1.03,\"y\":2.0,\"z\":3.0}}}");
Check("positions 3 cm apart differ", bigPos != null);

var quat = DiffOf("{\"P\":{\"Rotation\":{\"x\":0.0,\"y\":0.7071,\"z\":0.0,\"w\":0.7071}}}", "{\"P\":{\"Rotation\":{\"x\":-0.0,\"y\":-0.7071,\"z\":-0.0,\"w\":-0.7071}}}");
Check("quaternion q and -q are the same rotation", quat == null);

var quatTurn = DiffOf("{\"P\":{\"Rotation\":{\"x\":0.0,\"y\":0.0,\"z\":0.0,\"w\":1.0}}}", "{\"P\":{\"Rotation\":{\"x\":0.0,\"y\":0.7071,\"z\":0.0,\"w\":0.7071}}}");
Check("a real rotation is a change", quatTurn != null);

var zeroQuat = DiffOf("{\"P\":{\"SceneAuthoredRotation\":{\"x\":0.0,\"y\":0.0,\"z\":0.0,\"w\":0.0}}}", "{\"P\":{\"SceneAuthoredRotation\":{\"x\":0.0,\"y\":0.0,\"z\":0.0,\"w\":0.0}}}");
Check("unset (all-zero) quaternions compare equal", zeroQuat == null);

var same = JsonPatch.Diff(JToken.Parse("{\"a\":[1,2],\"b\":{\"c\":1.5}}"), JToken.Parse("{\"a\":[1,2],\"b\":{\"c\":1.5}}"));
Check("identical documents produce no patch", same == null);

var h1 = JsonPatch.Hash(JToken.Parse("{\"a\":1.00001,\"b\":2,\"l\":[{\"k\":1},{\"k\":2}]}"));
var h2 = JsonPatch.Hash(JToken.Parse("{\"b\":2,\"a\":1.0,\"l\":[{\"k\":2},{\"k\":1}]}"));
Check("hash ignores key order, list order and float noise", h1 == h2);

// --- rules: ignored, host-only, local --------------------------------------------------------
var ignored = DiffOf("{\"Services\":[{\"serviceId\":\"s\",\"lastUpdateTicks\":1}],\"InstalledGpuCount\":1,\"HardwareLayout\":{\"CaptureIsAuthoritative\":false}}",
    "{\"Services\":[{\"serviceId\":\"s\",\"lastUpdateTicks\":99}],\"InstalledGpuCount\":7,\"HardwareLayout\":{\"CaptureIsAuthoritative\":true}}");
Check("derived and wall-clock fields produce no patch", ignored == null);

var demandBefore = "{\"CustomerDemand\":{\"DailyCustomersReleased\":1},\"Services\":[{\"serviceId\":\"s\",\"hype\":1.0,\"name\":\"A\"}]}";
var demandAfter = "{\"CustomerDemand\":{\"DailyCustomersReleased\":4},\"Services\":[{\"serviceId\":\"s\",\"hype\":3.0,\"name\":\"A\"}]}";
Check("guest never sends host-only simulation state", DiffOf(demandBefore, demandAfter, WorldRules.Guest) == null);
Check("host does send host-only simulation state", DiffOf(demandBefore, demandAfter, WorldRules.Host) != null);

var renamed = DiffOf(demandBefore, demandAfter.Replace("\"A\"", "\"B\""), WorldRules.Guest);
Check("guest still sends player-made edits next to host-only fields", (string?)renamed?["Services"]?["u"]?["s"]?["o"]?["name"]?["s"] == "B" && renamed?["CustomerDemand"] == null);

var music = DiffOf("{\"MusicLibrary\":{\"PlaybackPositionSeconds\":1.0}}", "{\"MusicLibrary\":{\"PlaybackPositionSeconds\":9.0}}");
Check("music playback is per-player and never diffed", music == null);

var changed = SharedDoc.ChangedKeys(JObject.Parse("{\"WalletBalance\":1.0,\"MusicLibrary\":{\"V\":1},\"L\":[\"a\",\"b\"]}"),
    JObject.Parse("{\"WalletBalance\":1.00000001,\"MusicLibrary\":{\"V\":2},\"L\":[\"b\",\"a\"]}"), WorldRules.Host);
Check("ChangedKeys ignores local keys, float noise and set order", changed.Count == 0);

var hashA = SharedDoc.SharedHash(JObject.Parse("{\"WalletBalance\":5.0,\"PlayerPosition\":{\"x\":1},\"InstalledGpuCount\":1}"));
var hashB = SharedDoc.SharedHash(JObject.Parse("{\"WalletBalance\":5.0,\"PlayerPosition\":{\"x\":9},\"InstalledGpuCount\":4}"));
Check("shared hash ignores per-player and derived fields", hashA == hashB);

// The shared hash caches each field's hash per value object; a replaced value is hashed afresh.
var hashed = JObject.Parse("{\"WalletBalance\":5.0,\"UnlockedResearchIds\":[\"a\",\"b\"]}");
var hashBefore = SharedDoc.SharedHash(hashed);
Check("shared hash is stable for an unchanged document (cached fields)", SharedDoc.SharedHash(hashed) == hashBefore);
hashed["WalletBalance"] = 6.0;
var hashAfter = SharedDoc.SharedHash(hashed);
Check("shared hash changes when a field's value is replaced", hashAfter != hashBefore);
var sameContent = JObject.Parse("{\"WalletBalance\":6.0,\"UnlockedResearchIds\":[\"b\",\"a\"]}");
Check("shared hash of equal content in other objects (set order differs) is equal", SharedDoc.SharedHash(sameContent) == hashAfter);
hashed["WalletBalance"] = 5.0;
Check("shared hash returns to the old value when the old content comes back", SharedDoc.SharedHash(hashed) == hashBefore);

Check("Daily* is host-only and an accumulator", WorldRules.IsHostOnly("DailyRevenueAccumulated") && WorldRules.IsAccumulator("DailyRevenueAccumulated"));
Check("patterns cover descendants but not lookalike names", WorldRules.IsHostOnly("AiLab.Remaining") && !WorldRules.IsHostOnly("AiLabX"));
Check("element paths match [] patterns", WorldRules.IsHostOnly("ComputeJobs[].SataDriveReadProgress") && !WorldRules.IsHostOnly("ComputeJobs[].Label"));

// --- ownership table -------------------------------------------------------------------------
var live = new[] { "economy.services", "core.economy-progression", "minigame.apple.42", "core.hardware-layout" };
var unknown = new List<string>();
var owners = WorldOwners.Resolve(new[] { "Services", "AppleGame", "WalletBalance", "AiLab", "NoSuchKey" }, live, unknown);
Check("owner table resolves static and per-entity participants", owners.SetEquals(new[] { "economy.services", "minigame.apple.42", "core.economy-progression" }));
Check("data-only keys are known but restore nothing; unknown keys are reported", WorldOwners.IsKnown("AiLab") && unknown.SequenceEqual(new[] { "NoSuchKey" }));
Check("keys of a participant", WorldOwners.KeysOf(new[] { "core.economy-progression" }).Contains("WalletBalance") && WorldOwners.KeysOf(new[] { "minigame.apple.7" }).Contains("AppleGame"));

// A guest bought something (scene wallet 300, stale save object 377); a host IP change re-runs the economy restore.
var scene = JObject.Parse("{\"WalletBalance\":300,\"IntelligencePoints\":0,\"MiningCoinStates\":[],\"Services\":[]}");
var economyUpdate = JObject.Parse("{\"IntelligencePoints\":5}");
var written = WorldOwners.WithOwnedFields(economyUpdate, new[] { "core.economy-progression" }, k => scene[k]);
Check("partial restore writes the owner's other fields from the scene", (double)written["WalletBalance"]! == 300 && (double)written["IntelligencePoints"]! == 5);
Check("partial restore leaves fields of other owners out", written["Services"] == null && economyUpdate.Count == 1);

// A guest moves a box the host's delivery re-lined-up meanwhile: the guest's move wins, nothing duplicates.
var hostBoxes = JToken.Parse("{\"ShippingBoxes\":[{\"Position\":{\"x\":5,\"y\":0,\"z\":0},\"ProductIds\":[\"a\"]},{\"Position\":{\"x\":9,\"y\":0,\"z\":0},\"ProductIds\":[\"b\"]}]}");
var guestBefore = JToken.Parse("{\"ShippingBoxes\":[{\"Position\":{\"x\":1,\"y\":0,\"z\":0},\"ProductIds\":[\"a\"]}]}");
var guestAfter = JToken.Parse("{\"ShippingBoxes\":[{\"Position\":{\"x\":20,\"y\":0,\"z\":0},\"ProductIds\":[\"a\"]}]}");
var boxMove = JsonPatch.Diff(guestBefore, guestAfter, "HardwareLayout", WorldRules.Guest)!;
var cMove = 0;
var boxMoved = JsonPatch.Apply(hostBoxes.DeepClone(), boxMove, "HardwareLayout", WorldRules.Host, false, ref cMove);
var boxesAfter = boxMoved["ShippingBoxes"]!.ToList();
Check("guest move of a box the host re-arranged wins without duplicating", cMove == 0 && boxesAfter.Count == 2 && boxesAfter.Any(b => (double)b["Position"]!["x"]! == 20) && boxesAfter.All(b => (double)b["Position"]!["x"]! != 5));
var goneBoxes = JToken.Parse("{\"ShippingBoxes\":[{\"Position\":{\"x\":9,\"y\":0,\"z\":0},\"ProductIds\":[\"b\"]}]}");
var cGone = 0;
var notDuplicated = JsonPatch.Apply(goneBoxes.DeepClone(), boxMove, "HardwareLayout", WorldRules.Host, false, ref cGone);
Check("guest move of a box the host no longer has conflicts and adds nothing", cGone == 1 && notDuplicated["ShippingBoxes"]!.Count() == 1);

// --- shipping boxes: contents merge as counted deltas (GPU duplication fix) -------------------
JObject StockBox(double x, params string[] gpus) => new()
{
    ["Position"] = new JObject { ["x"] = x, ["y"] = 0.0, ["z"] = 0.0 },
    ["Rotation"] = new JObject { ["x"] = 0.0, ["y"] = 0.0, ["z"] = 0.0, ["w"] = 1.0 },
    ["IsOpened"] = true, ["IsGpuBoardStockBox"] = true, ["SelectedGpuStockIndex"] = 0,
    ["ProductIds"] = new JArray(gpus),
    ["GpuBoards"] = new JArray(gpus.Select(g => new JObject { ["GpuPrefabId"] = g, ["ComputeUnits"] = g == "gpu_tier2" ? 20 : 10, ["Quantity"] = 1 })),
};
JObject Layout(params JObject[] boxes) => new() { ["ShippingBoxes"] = new JArray(boxes) };
JToken ApplyHw(JToken world, JObject before, JObject after, bool force, out int conflicts)
{
    conflicts = 0;
    var patch = JsonPatch.Diff(before, after, "HardwareLayout", force ? WorldRules.Host : WorldRules.GuestOutbound)!;
    return JsonPatch.Apply(world.DeepClone(), patch, "HardwareLayout", WorldRules.Host, force, ref conflicts);
}
int Gpus(JToken layout) => layout["ShippingBoxes"]!.Sum(b => b["ProductIds"]!.Count());

var four = Layout(StockBox(1, "gpu_tier1", "gpu_tier1", "gpu_tier1", "gpu_tier1"));
var three = Layout(StockBox(1, "gpu_tier1", "gpu_tier1", "gpu_tier1"));
var afterHostTake = ApplyHw(four, four, three, force: true, out var cHostTake);
var afterBothTake = ApplyHw(afterHostTake, four, three, force: false, out var cBothTake);
Check("two players take from the same GPU case: two GPUs leave it, none duplicated", Gpus(afterBothTake) == 2 && afterBothTake["ShippingBoxes"]!.Count() == 1 && cHostTake == 0 && cBothTake == 0);
Check("the case's board list shrinks with its product list", afterBothTake["ShippingBoxes"]![0]!["GpuBoards"]!.Count() == 2);

var one = Layout(StockBox(1, "gpu_tier1"));
var empty = Layout(StockBox(1));
var hostTookLast = ApplyHw(one, one, empty, force: true, out _);
var guestTookLast = ApplyHw(hostTookLast, one, empty, force: false, out var cLast);
Check("both take the last GPU: the second take conflicts, the case stays empty", cLast == 1 && Gpus(guestTookLast) == 0 && guestTookLast["ShippingBoxes"]!.Count() == 1);

var movedFour = Layout(StockBox(6, "gpu_tier1", "gpu_tier1", "gpu_tier1", "gpu_tier1"));
var moveWhileTaken = ApplyHw(three, four, movedFour, force: false, out var cMoveTake);
Check("guest moves a case the host took from: new place, host's contents", cMoveTake == 0 && Gpus(moveWhileTaken) == 3 && (double)moveWhileTaken["ShippingBoxes"]![0]!["Position"]!["x"]! == 6);

var takeWhileMoved = ApplyHw(movedFour, four, three, force: false, out var cTakeMove);
Check("guest takes from a case the host moved: host's place, one GPU less", cTakeMove == 0 && Gpus(takeWhileMoved) == 3 && (double)takeWhileMoved["ShippingBoxes"]![0]!["Position"]!["x"]! == 6);

var mixed = Layout(StockBox(1, "gpu_tier1", "gpu_tier2", "gpu_tier1"));
var hostTookT1 = ApplyHw(mixed, mixed, Layout(StockBox(1, "gpu_tier2", "gpu_tier1")), force: true, out _);
var guestTookT2 = ApplyHw(hostTookT1, mixed, Layout(StockBox(1, "gpu_tier1", "gpu_tier1")), force: false, out var cMixed);
var leftIds = guestTookT2["ShippingBoxes"]![0]!["ProductIds"]!.Select(t => (string)t!).ToList();
var leftBoards = guestTookT2["ShippingBoxes"]![0]!["GpuBoards"]!.Select(t => (string)t["GpuPrefabId"]!).ToList();
Check("different GPUs taken from one case: both removals apply, lists stay aligned", cMixed == 0 && leftIds.SequenceEqual(new[] { "gpu_tier1" }) && leftBoards.SequenceEqual(leftIds));

JObject PlainBox(double x) => new() { ["Position"] = new JObject { ["x"] = x, ["y"] = 0.0, ["z"] = 0.0 }, ["IsOpened"] = false, ["ProductIds"] = new JArray("rack_tier1") };
var hostBase = Layout(PlainBox(1), PlainBox(9));
var worldAfterGuest = Layout(PlainBox(9));
var hostPicksBoth = ApplyHw(worldAfterGuest, hostBase, Layout(), force: true, out var cHostRace);
Check("host picks up two boxes, one already taken by the guest: one conflict, the uncontested one is removed", cHostRace == 1 && hostPicksBoth["ShippingBoxes"]!.Count() == 0);
var hostTakesGone = ApplyHw(Layout(PlainBox(9)), Layout(PlainBox(1)), Layout(), force: true, out var cGoneHost);
Check("host removal of an item the world no longer has never deletes an identical one elsewhere", cGoneHost == 1 && hostTakesGone["ShippingBoxes"]!.Count() == 1);
var drifted = ApplyHw(Layout(PlainBox(2.5)), Layout(PlainBox(1)), Layout(), force: true, out var cDrift);
Check("host removal still finds its item after drift within 3 m", cDrift == 0 && drifted["ShippingBoxes"]!.Count() == 0);
var emptied = ApplyHw(Layout(StockBox(1, "gpu_tier1")), Layout(StockBox(1, "gpu_tier1", "gpu_tier1")), Layout(), force: true, out var cEmptied);
Check("host recycles a case whose contents another player changed: removed, no conflict", cEmptied == 0 && emptied["ShippingBoxes"]!.Count() == 0);

var closed = Layout(new JObject { ["Position"] = new JObject { ["x"] = 1.0, ["y"] = 0.0, ["z"] = 0.0 }, ["IsOpened"] = false, ["ProductIds"] = new JArray("rack_tier3") });
var opened = Layout(new JObject { ["Position"] = new JObject { ["x"] = 1.0, ["y"] = 0.0, ["z"] = 0.0 }, ["IsOpened"] = true, ["ProductIds"] = new JArray("rack_tier3") });
var hostMovedClosed = Layout(new JObject { ["Position"] = new JObject { ["x"] = 2.0, ["y"] = 0.0, ["z"] = 0.0 }, ["IsOpened"] = false, ["ProductIds"] = new JArray("rack_tier3") });
var openMoved = ApplyHw(hostMovedClosed, closed, opened, force: false, out var cOpen);
Check("guest opens a box the host moved: one opened box, no duplicate", cOpen == 0 && openMoved["ShippingBoxes"]!.Count() == 1 && (bool)openMoved["ShippingBoxes"]![0]!["IsOpened"]!);

// --- purchases: whole-patch refusal and the host's spend guard --------------------------------
var spend = JObject.Parse("{\"WalletBalance\":{\"n\":-100.0,\"v\":20.0}}");
Check("a purchase that overdraws the shared wallet is refused", AissMultiplayer.Merge.PurchaseCheck.RejectReason(spend, new JValue(-30.0), new List<string>()) == "insufficient funds");
Check("a purchase that conflicts anywhere is refused whole", AissMultiplayer.Merge.PurchaseCheck.RejectReason(spend, new JValue(50.0), new List<string> { "MegabyteHardwareStore" }) != null);
Check("a covered, clean purchase merges", AissMultiplayer.Merge.PurchaseCheck.RejectReason(spend, new JValue(0.0), new List<string>()) == null);
Check("a hardware conflict refuses the patch even without spending", AissMultiplayer.Merge.PurchaseCheck.RejectReason(new JObject(), null, new List<string> { "HardwareLayout" }) != null);
Check("income (positive delta) never counts as a spend", AissMultiplayer.Merge.PurchaseCheck.RejectReason(JObject.Parse("{\"WalletBalance\":{\"n\":5.0,\"v\":5.0}}"), new JValue(-1.0), new List<string>()) == null);
Check("set-form wallet change is read as a delta", Math.Abs(AissMultiplayer.Merge.PurchaseCheck.WalletDelta(JObject.Parse("{\"WalletBalance\":{\"s\":40.0,\"b\":100.0}}")) + 60.0) < 1e-9);
Check("host spend guard: scene 100, guest already spent 70 -> 40 refused, 30 allowed", !AissMultiplayer.Merge.PurchaseCheck.CanSpend(40f, 100.0, -70.0) && AissMultiplayer.Merge.PurchaseCheck.CanSpend(30f, 100.0, -70.0));

// --- services: plans keyed by planType, simulation fields host-only ---------------------------
string Svc(int subsPro, double pricePro, int subsFree) =>
    $"{{\"Services\":[{{\"serviceId\":\"dream-ai-platform\",\"hype\":1.0,\"plans\":[{{\"planType\":3,\"pricePerDay\":0.0,\"subscribers\":{subsFree},\"isEnabled\":true}},{{\"planType\":1,\"pricePerDay\":{pricePro.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"subscribers\":{subsPro},\"isEnabled\":true}}]}}]}}";
var simOnly = DiffOf(Svc(10, 5, 100), Svc(12, 5, 140));
Check("host subscriber change is a keyed plan update, not a multiset remove/add", simOnly?["Services"]?["u"]?["dream-ai-platform"]?["o"]?["plans"]?["k"]?.ToString() == "planType");
Check("guest never sends simulated plan fields", DiffOf(Svc(10, 5, 100), Svc(12, 5, 140), WorldRules.GuestOutbound) == null);
var priceEdit = Merge(Svc(10, 5, 100), Svc(10, 9, 100), Svc(15, 5, 180), out var cPrice, rules: WorldRules.GuestOutbound);
var proPlan = priceEdit["Services"]![0]!["plans"]!.First(p => (int)p["planType"]! == 1);
Check("guest price edit merges while the host simulation moves subscribers", cPrice == 0 && (double)proPlan["pricePerDay"]! == 9 && (int)proPlan["subscribers"]! == 15);
Check("service status and plan customers are host-only", WorldRules.IsHostOnly("Services[].status") && WorldRules.IsHostOnly("Services[].plans[].customerHistory") && WorldRules.IsHostOnly("Services[].plans[].pendingNewUsers"));

// --- guest outbound rules: Daily* deltas, command-only fields ---------------------------------
var dailyGuest = DiffOf("{\"DailyHardwareExpenses\":100.0,\"ServiceOnline\":true,\"CustomerDemand\":{\"A\":1}}", "{\"DailyHardwareExpenses\":150.0,\"ServiceOnline\":false,\"CustomerDemand\":{\"A\":2}}", WorldRules.GuestOutbound);
Check("guest sends its Daily* change as an additive delta", (double?)dailyGuest?["DailyHardwareExpenses"]?["n"] == 50.0);
Check("guest never sends command-only or host-only fields", dailyGuest?["ServiceOnline"] == null && dailyGuest?["CustomerDemand"] == null);
var dailyMerged = Merge("{\"DailyHardwareExpenses\":100.0}", "{\"DailyHardwareExpenses\":150.0}", "{\"DailyHardwareExpenses\":130.0}", out var cDaily, rules: WorldRules.GuestOutbound);
Check("guest Daily* delta adds onto the host's day total", cDaily == 0 && (double)dailyMerged["DailyHardwareExpenses"]! == 180.0);
Check("host-side urgency rules still treat Daily* as host-only", DiffOf("{\"DailyRevenueAccumulated\":1.0}", "{\"DailyRevenueAccumulated\":2.0}", WorldRules.Guest) == null);
Check("selected mining coin is per player", DiffOf("{\"MiningCoinId\":\"BTC\"}", "{\"MiningCoinId\":\"ETH\"}") == null);

// --- incremental hardware plan ----------------------------------------------------------------
JObject Gpu(int slot, string prefab = "gpu_tier1") => new() { ["GpuPrefabId"] = prefab, ["StartSlotIndex"] = slot, ["ModuleId"] = "", ["SocketId"] = "" };
JObject Pose(double x) => new() { ["x"] = x, ["y"] = 0.0, ["z"] = 0.0 };
JObject Rack(string id, double x, params JObject[] gpus) => new()
{
    ["RackId"] = id, ["ProductId"] = "rack_tier3", ["Position"] = Pose(x), ["Rotation"] = new JObject { ["x"] = 0.0, ["y"] = 0.0, ["z"] = 0.0, ["w"] = 1.0 },
    ["ModularUnitsSerialized"] = true, ["InstalledUnits"] = new JArray(new JObject { ["ModuleId"] = id + "-m1", ["ModuleTypeId"] = "rack_module_gpu_2", ["StartU"] = 1, ["BayIndex"] = 0 }),
    ["InstalledHardware"] = new JArray(), ["InstalledGpus"] = new JArray(gpus),
};
JObject Placeable(string id, double x, string product = "rack_tier3") => new()
{
    ["ProductId"] = product, ["RackId"] = id, ["Position"] = Pose(x), ["Rotation"] = new JObject { ["x"] = 0.0, ["y"] = 0.0, ["z"] = 0.0, ["w"] = 1.0 },
    ["HasSceneAuthoredPose"] = false, ["WorkbenchMountPath"] = "", ["EmptyCarrierSlotIds"] = new JArray(),
};
JObject Loose(string prefab, double x, string mountPath = "", string carrierId = "") => new()
{
    ["GpuPrefabId"] = prefab, ["Position"] = Pose(x), ["Rotation"] = new JObject { ["x"] = 0.0, ["y"] = 0.0, ["z"] = 0.0, ["w"] = 1.0 },
    ["WorkbenchSlotPath"] = "", ["CarrierBoardSlotPath"] = "", ["CarrierPersistentId"] = carrierId, ["CarrierMountSlotPath"] = mountPath,
    ["CarrierOwnerModuleId"] = "", ["CarrierMountSlotId"] = "",
};
JObject Hw(JObject[] placeables, JObject[] racks, JObject[]? loose = null, JObject[]? boxes = null) => new()
{
    ["CaptureIsAuthoritative"] = true, ["Placeables"] = new JArray(placeables), ["Racks"] = new JArray(racks), ["Shelves"] = new JArray(),
    ["LooseGpus"] = new JArray(loose ?? Array.Empty<JObject>()), ["LooseRackUnits"] = new JArray(), ["Carriers"] = new JArray(),
    ["LooseAcceleratorBaseboards"] = new JArray(), ["ShippingBoxes"] = new JArray(boxes ?? Array.Empty<JObject>()),
};
AissMultiplayer.Hardware.Incremental.HardwarePlan PlanOf(JObject before, JObject after) => AissMultiplayer.Hardware.Incremental.HardwareDiff.Plan(before, after);
int Ops(AissMultiplayer.Hardware.Incremental.HardwarePlan plan, AissMultiplayer.Hardware.Incremental.HardwareOpKind kind) => plan.Count(kind);
var K = typeof(AissMultiplayer.Hardware.Incremental.HardwareOpKind);

var baseHw = Hw(new[] { Placeable("r1", 0), Placeable("r2", 2) }, new[] { Rack("r1", 0, Gpu(0)), Rack("r2", 2, Gpu(0), Gpu(1)) });
var installHw = Hw(new[] { Placeable("r1", 0), Placeable("r2", 2) }, new[] { Rack("r1", 0, Gpu(0), Gpu(1)), Rack("r2", 2, Gpu(0), Gpu(1)) });
var install = PlanOf(baseHw, installHw);
Check("GPU install is one slot op on one rack", install.FallbackReason == null && install.Ops.Count == 1 && Ops(install, AissMultiplayer.Hardware.Incremental.HardwareOpKind.AddRackGpu) == 1 && install.Ops[0].Owner == "r1");
var removeGpu = PlanOf(installHw, baseHw);
Check("GPU removal is one slot op", removeGpu.Ops.Count == 1 && Ops(removeGpu, AissMultiplayer.Hardware.Incremental.HardwareOpKind.RemoveRackGpu) == 1);
var swapHw = Hw(new[] { Placeable("r1", 0), Placeable("r2", 2) }, new[] { Rack("r1", 0, Gpu(0, "gpu_tier2")), Rack("r2", 2, Gpu(0), Gpu(1)) });
var swap = PlanOf(baseHw, swapHw);
Check("GPU model change in a slot is remove + add", Ops(swap, AissMultiplayer.Hardware.Incremental.HardwareOpKind.RemoveRackGpu) == 1 && Ops(swap, AissMultiplayer.Hardware.Incremental.HardwareOpKind.AddRackGpu) == 1 && swap.Ops.Count == 2);
var wideHw = Hw(new[] { Placeable("r1", 0), Placeable("r2", 2) }, new[] { Rack("r1", 0, Gpu(2, "gpu_wide")), Rack("r2", 2, Gpu(0), Gpu(1)) });
var wideMoved = Hw(new[] { Placeable("r1", 0), Placeable("r2", 2) }, new[] { Rack("r1", 0, Gpu(4, "gpu_wide")), Rack("r2", 2, Gpu(0), Gpu(1)) });
var wide = PlanOf(wideHw, wideMoved);
Check("two-slot GPU moved within its rack: its old slot is freed, its new slot filled", Ops(wide, AissMultiplayer.Hardware.Incremental.HardwareOpKind.RemoveRackGpu) == 1 && Ops(wide, AissMultiplayer.Hardware.Incremental.HardwareOpKind.AddRackGpu) == 1 && wide.Ops[0].Kind == AissMultiplayer.Hardware.Incremental.HardwareOpKind.RemoveRackGpu);

var carrierBefore = Loose("gpu_tier1", 0.3, "Chassis/Mount_A", "id-host");
var carrierAfter = Loose("gpu_tier1", 1.7, "Chassis/Mount_A", "id-guest");
var movedHw = Hw(new[] { Placeable("r1", 1.4), Placeable("r2", 2) }, new[] { Rack("r1", 1.4, Gpu(0)), Rack("r2", 2, Gpu(0), Gpu(1)) }, new[] { carrierAfter });
var rackMove = PlanOf(Hw(new[] { Placeable("r1", 0), Placeable("r2", 2) }, new[] { Rack("r1", 0, Gpu(0)), Rack("r2", 2, Gpu(0), Gpu(1)) }, new[] { carrierBefore }), movedHw);
Check("rack move: one placeable move, no GPU or carrier ops (their poses follow the rack)", rackMove.FallbackReason == null && rackMove.Ops.Count == 1 && rackMove.Ops[0].Kind == AissMultiplayer.Hardware.Incremental.HardwareOpKind.MovePlaceable);

var withLooseModule = (JObject)baseHw.DeepClone();
((JArray)withLooseModule["LooseRackUnits"]!).Add(new JObject { ["UnitId"] = "r1-m1", ["ModuleId"] = "r1-m1", ["ModuleTypeId"] = "rack_module_gpu_2" });
((JArray)withLooseModule["Racks"]![0]!["InstalledUnits"]!).RemoveAll();
var moduleOut = PlanOf(baseHw, withLooseModule);
Check("module pulled out of a rack: that rack is rebuilt and the module placed loose, no full restore",
    moduleOut.FallbackReason == null && Ops(moduleOut, AissMultiplayer.Hardware.Incremental.HardwareOpKind.RebuildRack) == 1 && Ops(moduleOut, AissMultiplayer.Hardware.Incremental.HardwareOpKind.AddLooseUnit) == 1 && moduleOut.Ops.Count == 2);
var moduleIn = PlanOf(withLooseModule, baseHw);
Check("loose module put into a rack: removed loose before its rack is rebuilt",
    moduleIn.FallbackReason == null && moduleIn.Ops.Count == 2 && moduleIn.Ops[0].Kind == AissMultiplayer.Hardware.Incremental.HardwareOpKind.RemoveLooseUnit && moduleIn.Ops[1].Kind == AissMultiplayer.Hardware.Incremental.HardwareOpKind.RebuildRack);
JObject LooseUnit(string id, double x, params JObject[] gpus) => new()
{
    ["UnitId"] = id, ["ModuleId"] = id, ["ModuleTypeId"] = "rack_module_gpu_4", ["Position"] = Pose(x), ["Rotation"] = new JObject { ["x"] = 0.0, ["y"] = 0.0, ["z"] = 0.0, ["w"] = 1.0 },
    ["WorkbenchMountPath"] = "", ["EmptyCarrierSlotIds"] = new JArray(), ["InstalledGpus"] = new JArray(gpus),
};
JObject WithUnits(params JObject[] units)
{
    var hw = (JObject)baseHw.DeepClone();
    foreach (var unit in units)
    {
        ((JArray)hw["LooseRackUnits"]!).Add(unit);
    }

    return hw;
}
var unitMoved = PlanOf(WithUnits(LooseUnit("u1", 5), LooseUnit("u2", 8)), WithUnits(LooseUnit("u1", 6.5), LooseUnit("u2", 8)));
Check("loose module moved on the floor: one move, nothing else", unitMoved.FallbackReason == null && unitMoved.Ops.Count == 1 && unitMoved.Ops[0].Kind == AissMultiplayer.Hardware.Incremental.HardwareOpKind.MoveLooseUnit && unitMoved.Ops[0].Owner == "u1");
var unitGpu = PlanOf(WithUnits(LooseUnit("u1", 5)), WithUnits(LooseUnit("u1", 5, Gpu(0))));
Check("GPU into a loose module: that module is replaced, nothing else", unitGpu.FallbackReason == null && unitGpu.Ops.Count == 2 && Ops(unitGpu, AissMultiplayer.Hardware.Incremental.HardwareOpKind.RemoveLooseUnit) == 1 && Ops(unitGpu, AissMultiplayer.Hardware.Incremental.HardwareOpKind.AddLooseUnit) == 1);
var unitNew = PlanOf(baseHw, WithUnits(LooseUnit("u1", 5)));
Check("unboxed module appears: one add", unitNew.FallbackReason == null && unitNew.Ops.Count == 1 && unitNew.Ops[0].Kind == AissMultiplayer.Hardware.Incremental.HardwareOpKind.AddLooseUnit);
var unitGone = PlanOf(WithUnits(LooseUnit("u1", 5)), baseHw);
Check("loose module removed: one removal", unitGone.FallbackReason == null && unitGone.Ops.Count == 1 && unitGone.Ops[0].Kind == AissMultiplayer.Hardware.Incremental.HardwareOpKind.RemoveLooseUnit);
var carrierGpu = Loose("gpu_tier1", 5);
carrierGpu["CarrierOwnerModuleId"] = "u1";
carrierGpu["CarrierMountSlotId"] = "m0";
var withCarrierGpu = WithUnits(LooseUnit("u1", 5));
((JArray)withCarrierGpu["LooseGpus"]!).Add(carrierGpu);
var carrierUnitChanged = (JObject)withCarrierGpu.DeepClone();
carrierUnitChanged["LooseRackUnits"]![0]!["EmptyCarrierSlotIds"] = new JArray("m1");
Check("loose module holding carrier GPUs changed beyond a move falls back", PlanOf(withCarrierGpu, carrierUnitChanged).FallbackReason?.Contains("carrier GPUs") == true);
var carrierUnitMoved = (JObject)withCarrierGpu.DeepClone();
carrierUnitMoved["LooseRackUnits"]![0]!["Position"] = Pose(7);
var carrierMove = PlanOf(withCarrierGpu, carrierUnitMoved);
Check("loose module holding carrier GPUs can still move", carrierMove.FallbackReason == null && carrierMove.Ops.Count == 1 && carrierMove.Ops[0].Kind == AissMultiplayer.Hardware.Incremental.HardwareOpKind.MoveLooseUnit);
Check("a loose module settling after placement is not a failed restore",
    AissMultiplayer.Hardware.Incremental.HardwareDiff.SubstantialDifferences(WithUnits(LooseUnit("u1", 5)), WithUnits(LooseUnit("u1", 5.04))).Count == 0);

var structural = (JObject)baseHw.DeepClone();
((JArray)structural["Racks"]![0]!["InstalledUnits"]!).Add(new JObject { ["ModuleId"] = "r1-m2", ["ModuleTypeId"] = "rack_module_gpu_2", ["StartU"] = 3, ["BayIndex"] = 1 });
var rebuild = PlanOf(baseHw, structural);
Check("module change inside one rack rebuilds just that rack", rebuild.FallbackReason == null && rebuild.Ops.Count == 1 && rebuild.Ops[0].Kind == AissMultiplayer.Hardware.Incremental.HardwareOpKind.RebuildRack && rebuild.Ops[0].Owner == "r1");

var cooler = Placeable("", 5, "cool_tier1");
var coolerNear = Placeable("", 6, "cool_tier1");
var coolerFar = Placeable("", 15, "cool_tier1");
var coolerMove = PlanOf(Hw(new[] { cooler }, Array.Empty<JObject>()), Hw(new[] { coolerNear }, Array.Empty<JObject>()));
Check("unkeyed placeable moved 1 m is a move", coolerMove.Ops.Count == 1 && coolerMove.Ops[0].Kind == AissMultiplayer.Hardware.Incremental.HardwareOpKind.MovePlaceable);
var coolerJump = PlanOf(Hw(new[] { cooler }, Array.Empty<JObject>()), Hw(new[] { coolerFar }, Array.Empty<JObject>()));
Check("unkeyed placeable moved 10 m is a removal plus a spawn", Ops(coolerJump, AissMultiplayer.Hardware.Incremental.HardwareOpKind.RemovePlaceable) == 1 && Ops(coolerJump, AissMultiplayer.Hardware.Incremental.HardwareOpKind.AddPlaceable) == 1);

var newRack = PlanOf(baseHw, Hw(new[] { Placeable("r1", 0), Placeable("r2", 2), Placeable("r3", 4) }, new[] { Rack("r1", 0, Gpu(0)), Rack("r2", 2, Gpu(0), Gpu(1)), Rack("r3", 4, Gpu(0)) }));
Check("placing a new rack spawns it and builds its contents, nothing else", newRack.FallbackReason == null && Ops(newRack, AissMultiplayer.Hardware.Incremental.HardwareOpKind.AddPlaceable) == 1 && Ops(newRack, AissMultiplayer.Hardware.Incremental.HardwareOpKind.RebuildRack) == 1 && newRack.Ops.Count == 2);
var orphanRack = PlanOf(baseHw, Hw(new[] { Placeable("r1", 0), Placeable("r2", 2) }, new[] { Rack("r1", 0, Gpu(0)), Rack("r2", 2, Gpu(0), Gpu(1)), Rack("r3", 4) }));
Check("a rack without its placeable cannot be applied incrementally", orphanRack.FallbackReason != null);
var repack = PlanOf(baseHw, Hw(new[] { Placeable("r1", 0) }, new[] { Rack("r1", 0, Gpu(0)) }, boxes: new[] { new JObject { ["ProductIds"] = new JArray("rack_tier3"), ["IsPlaceableRepack"] = true, ["Position"] = Pose(2) } }));
Check("repacking a rack removes its placeable and adds a box", repack.FallbackReason == null && Ops(repack, AissMultiplayer.Hardware.Incremental.HardwareOpKind.RemovePlaceable) == 1 && Ops(repack, AissMultiplayer.Hardware.Incremental.HardwareOpKind.AddBox) == 1);

var freeA = Loose("gpu_tier1", 1);
var freeB = Loose("gpu_tier1", 2);
var freeMove = PlanOf(Hw(Array.Empty<JObject>(), Array.Empty<JObject>(), new[] { freeA }), Hw(Array.Empty<JObject>(), Array.Empty<JObject>(), new[] { Loose("gpu_tier1", 2.5) }));
Check("free GPU moved is a move of the same object", freeMove.Ops.Count == 1 && freeMove.Ops[0].Kind == AissMultiplayer.Hardware.Incremental.HardwareOpKind.MoveLooseGpu);
var freeSwap = PlanOf(Hw(Array.Empty<JObject>(), Array.Empty<JObject>(), new[] { freeA, freeB }), Hw(Array.Empty<JObject>(), Array.Empty<JObject>(), new[] { freeB, freeA }));
Check("two identical free GPUs swapping places is no change", freeSwap.IsEmpty);
var intoCarrier = PlanOf(Hw(Array.Empty<JObject>(), Array.Empty<JObject>(), new[] { freeA }), Hw(Array.Empty<JObject>(), Array.Empty<JObject>(), new[] { Loose("gpu_tier1", 0.3, "Chassis/Mount_B") }));
Check("free GPU into a carrier: removed from the floor, seated by mount", Ops(intoCarrier, AissMultiplayer.Hardware.Incremental.HardwareOpKind.RemoveLooseGpu) == 1 && Ops(intoCarrier, AissMultiplayer.Hardware.Incremental.HardwareOpKind.AddLooseGpu) == 1 && intoCarrier.FallbackReason == null);
var carrierIds = PlanOf(Hw(Array.Empty<JObject>(), Array.Empty<JObject>(), new[] { carrierBefore }), Hw(Array.Empty<JObject>(), Array.Empty<JObject>(), new[] { Loose("gpu_tier1", 0.3, "Chassis/Mount_A", "other-id") }));
Check("a carrier id generated per machine is not a change", carrierIds.IsEmpty);

var legacy = (JObject)baseHw.DeepClone();
((JArray)legacy["Racks"]![0]!["InstalledGpus"]!).Add(Gpu(-1));
Check("legacy carrier GPU record falls back with a reason", PlanOf(baseHw, legacy).FallbackReason?.Contains("legacy") == true);
var acceleratorOut = (JObject)baseHw.DeepClone();
((JArray)acceleratorOut["LooseAcceleratorBaseboards"]!).Add(new JObject { ["HardwareInstanceId"] = "acc1", ["Position"] = Pose(3) });
Check("accelerator moved socket -> floor falls back", PlanOf(baseHw, acceleratorOut).FallbackReason?.Contains("LooseAcceleratorBaseboards") == true);
Check("no baseline falls back", PlanOf(null!, baseHw).FallbackReason == "no baseline");
var dupIdsHw = Hw(new[] { Placeable("r1", 0), Placeable("r1", 2) }, new[] { Rack("r1", 0) });
Check("duplicate rack ids fall back", PlanOf(dupIdsHw, dupIdsHw).FallbackReason != null);
var many = Hw(new[] { Placeable("r1", 0) }, new[] { Rack("r1", 0, Enumerable.Range(0, 20).Select(i => Gpu(i)).ToArray()) });
var manyChanged = Hw(new[] { Placeable("r1", 0) }, new[] { Rack("r1", 0, Enumerable.Range(0, 20).Select(i => Gpu(i, "gpu_tier2")).ToArray()) });
Check("replacing most of the facility falls back to the full restore", PlanOf(many, manyChanged).FallbackReason?.Contains("changes of") == true);
Check("identical layouts plan nothing", PlanOf(baseHw, (JObject)baseHw.DeepClone()).IsEmpty);
Check("plan orders removals before additions", PlanOf(Hw(Array.Empty<JObject>(), Array.Empty<JObject>(), new[] { freeA }), Hw(new[] { Placeable("", 5, "cool_tier1") }, Array.Empty<JObject>())).Ops[0].Kind == AissMultiplayer.Hardware.Incremental.HardwareOpKind.RemoveLooseGpu);
_ = K;

// --- keyed slots: the same slot filled twice conflicts ------------------------------------------
string RackDoc(params string[] slots) => "{\"HardwareLayout\":{\"Racks\":[{\"RackId\":\"r1\",\"InstalledGpus\":[" +
    string.Join(",", slots.Select(s => { var p = s.Split(':'); return $"{{\"StartSlotIndex\":{p[0]},\"GpuPrefabId\":\"{p[1]}\"}}"; })) + "]}]}}";
var sameSlot = Merge(RackDoc("0:a"), RackDoc("0:a", "7:b"), RackDoc("0:a", "7:c"), out var cSlot, rules: WorldRules.GuestOutbound);
var slotGpus = sameSlot["HardwareLayout"]!["Racks"]![0]!["InstalledGpus"]!;
Check("two players filling the same rack slot: the second is a conflict, the slot keeps one GPU", cSlot == 1 && slotGpus.Count() == 2 && (string)slotGpus.First(g => (int)g["StartSlotIndex"]! == 7)["GpuPrefabId"]! == "c");
var otherSlot = Merge(RackDoc("0:a"), RackDoc("0:a", "6:b"), RackDoc("0:a", "7:c"), out var cOther, rules: WorldRules.GuestOutbound);
Check("different slots filled at once both stay", cOther == 0 && otherSlot["HardwareLayout"]!["Racks"]![0]!["InstalledGpus"]!.Count() == 3);
var sameAdd = Merge(RackDoc("0:a"), RackDoc("0:a", "7:b"), RackDoc("0:a", "7:b"), out var cSame, rules: WorldRules.GuestOutbound);
Check("re-adding an identical element is not a conflict", cSame == 0 && sameAdd["HardwareLayout"]!["Racks"]![0]!["InstalledGpus"]!.Count() == 2);

// --- command arguments are validated (a guest packet is untrusted) ----------------------------
bool Throws(Action action)
{
    try
    {
        action();
        return false;
    }
    catch (ArgumentException)
    {
        return true;
    }
}

var cmdArgs = JObject.Parse("{\"price\":1e400,\"nan\":\"NaN\",\"big\":5000000,\"plan\":1,\"badPlan\":99,\"name\":\"x\",\"on\":true}");
Check("non-finite numbers are refused", Throws(() => AissMultiplayer.Commands.CommandArgs.Number(cmdArgs, "price")) && Throws(() => AissMultiplayer.Commands.CommandArgs.Number(cmdArgs, "nan")));
Check("numbers are clamped to the allowed range", AissMultiplayer.Commands.CommandArgs.Number(cmdArgs, "big", 0f, 1000f) == 1000f);
Check("enum values outside the game's enum are refused", Throws(() => AissMultiplayer.Commands.CommandArgs.Enum<DayOfWeek>(cmdArgs, "badPlan")) && AissMultiplayer.Commands.CommandArgs.Enum<DayOfWeek>(cmdArgs, "plan") == DayOfWeek.Monday);
Check("wrong argument types are refused", Throws(() => AissMultiplayer.Commands.CommandArgs.Flag(cmdArgs, "name")) && Throws(() => AissMultiplayer.Commands.CommandArgs.Text(cmdArgs, "on")) && Throws(() => AissMultiplayer.Commands.CommandArgs.Integer(cmdArgs, "missing")));

// --- round 3: command-only state, same-value purchase races, sweep planning -------------------------
Check("jobs are command-only: a guest never sends ComputeJobs (not even a new element)",
    DiffOf("{\"ComputeJobs\":[{\"Id\":\"a\",\"Label\":\"x\"}]}", "{\"ComputeJobs\":[{\"Id\":\"a\",\"Label\":\"x\"},{\"Id\":\"b\",\"Label\":\"y\"}]}", WorldRules.GuestOutbound) == null);
Check("vision masks are host-only and the selected image is per player",
    WorldRules.IsHostOnly("ComputeJobs[].VisionFiles[].MaskBase64") && (WorldRules.Flags("ComputeJobs[].SelectedVisionFile") & PathFlags.Ignored) != 0);
var megabyteBefore = "{\"WalletBalance\":100.0,\"MegabyteHardwareStore\":{\"Stock\":[{\"ProductId\":\"gpu\",\"Quantity\":1,\"AwaitingPickup\":false,\"UnitPrice\":40.0}]}}";
var megabyteAfter = "{\"WalletBalance\":60.0,\"MegabyteHardwareStore\":{\"Stock\":[{\"ProductId\":\"gpu\",\"Quantity\":0,\"AwaitingPickup\":true,\"UnitPrice\":40.0}]}}";
var megabyteGuest = DiffOf(megabyteBefore, megabyteAfter, WorldRules.GuestOutbound);
Check("store stock and pickup flags are command-only: a guest-side purchase could not take the item", megabyteGuest?["MegabyteHardwareStore"] == null);
Check("counters bought on the host are command-only (permits, grid, dock, research, OEM orders, claims)",
    new[] { "StorefrontSignEditPermits", "GridExpansionCount", "GridExpansionOwnedCells", "InstalledReceptionDriveDockCount", "UnlockedResearchIds", "OemRetail.NextSkuSerial",
        "OemRetail.Orders", "MinigameRewardDeliveries.Trophies[].Claimed", "AppleGame.ClaimedRewardMask", "OfficeInteriorFinishes.Applied", "Mails[].contractAccepted", "PreferredBatchSizeVis" }
        .All(p => (WorldRules.Flags(p) & PathFlags.CommandOnly) != 0));
Check("player-edited neighbours stay ordinary state (OEM drafts, finish packages, high scores, mail read flags)",
    new[] { "OemRetail.SpeakerRetailPrice", "OfficeInteriorFinishes.Packages", "AppleGame.HighScore", "Mails[].isRead", "MegabyteHardwareStore.Stock[].ProductId" }
        .All(p => (WorldRules.Flags(p) & (PathFlags.CommandOnly | PathFlags.HostOnly)) == 0));

int Races(string baseJson, string theirsJson, string hostJson, out int conflicts, out JObject merged)
{
    JsonPatch.ResetRaces();
    merged = Merge(baseJson, theirsJson, hostJson, out conflicts);
    return JsonPatch.SameValueRaces;
}

var slotBase = "{\"S\":{\"Q\":1}}";
var raced = Races(slotBase, "{\"S\":{\"Q\":0}}", "{\"S\":{\"Q\":0}}", out var cRaced, out _);
Check("the same change made by both players is a same-value race, not a conflict", raced == 1 && cRaced == 0);
var clean = Races(slotBase, "{\"S\":{\"Q\":0}}", slotBase, out var cClean2, out _);
Check("an ordinary guarded set is no race", clean == 0 && cClean2 == 0);
var differing = Races(slotBase, "{\"S\":{\"Q\":0}}", "{\"S\":{\"Q\":5}}", out var cDiffering, out _);
Check("a different concurrent value stays a conflict, not a race", differing == 0 && cDiffering == 1);
JsonPatch.ResetRaces();
var forcedRace = 0;
JsonPatch.Apply(JObject.Parse("{\"Q\":0}"), JObject.Parse("{\"o\":{\"Q\":{\"s\":0,\"b\":1}}}"), "S", WorldRules.Host, force: true, ref forcedRace);
Check("the host's own forced capture never counts as a race", JsonPatch.SameValueRaces == 0);
var spendPatch = JObject.Parse("{\"WalletBalance\":{\"n\":-40.0,\"v\":60.0}}");
Check("a purchase that raced another player's identical purchase is refused whole (one item, one charge)",
    AissMultiplayer.Merge.PurchaseCheck.RejectReason(spendPatch, new JValue(20.0), new List<string>(), new List<string> { "InstalledReceptionDriveDockCount" })?.Contains("same purchase") == true);
Check("a race without spending is harmless state and merges",
    AissMultiplayer.Merge.PurchaseCheck.RejectReason(new JObject(), new JValue(20.0), new List<string>(), new List<string> { "CompanyName" }) == null);

var planner = new SweepPlanner();
var ids = new[] { "a", "b", "c", "d", "e" };
var costs = new Dictionary<string, double> { ["a"] = 0.5, ["b"] = 0.5, ["c"] = 1.5, ["d"] = 0.3, ["e"] = 0.2 };
var first = planner.Next(ids, id => costs[id]);
Check("a sweep slice stops at the cost budget", string.Join(",", first) == "a,b" && planner.StartedCycle);
var second = planner.Next(ids, id => costs[id]);
Check("the next slice continues where the last stopped", string.Join(",", second) == "c,d,e");
var lonely = new SweepPlanner().Next(new[] { "big" }, _ => 10.0);
Check("a participant over the budget is still swept, alone", lonely.Count == 1);
var resting = new SweepPlanner();
var seen = new List<string>();
for (var i = 0; i < 40; i++)
{
    var slice = resting.Next(new[] { "slow", "fast" }, id => id == "slow" ? 1.6 : 0.1);
    seen.AddRange(slice);
    resting.Report(slice, changed: false);
}

var slowCount = seen.Count(x => x == "slow");
var fastCount = seen.Count(x => x == "fast");
Check("a costly participant that never changes rests most cycles; cheap ones are swept every cycle", slowCount < fastCount / 2 && slowCount > 0);
Check("unknown costs count as cheap but finite", new SweepPlanner().Next(new[] { "x", "y", "z", "w", "v" }, _ => double.NaN).Count == 4);



// --- positional object lists (store slots) ------------------------------------------------
string Stock(params string[] slots) => "{\"MegabyteHardwareStore\":{\"Stock\":[" + string.Join(",", slots.Select(x => x == "" ? "{\"ProductId\":\"\",\"Quantity\":0}" : $"{{\"ProductId\":\"{x.Split(':')[0]}\",\"Quantity\":{x.Split(':')[1]}}}")) + "]}}";
var stockMerged = Merge(Stock("rack:1", "", "gpu:1", "ac:1"), Stock("rack:1", "", "gpu:0", "ac:1"), Stock("rack:1", "", "gpu:1", "ac:1"), out var cStock, force: true);
Check("a store slot change keeps every slot at its index (no multiset re-ordering)",
    cStock == 0 && string.Join(",", stockMerged["MegabyteHardwareStore"]!["Stock"]!.Select(e => $"{e["ProductId"]}:{e["Quantity"]}")) == "rack:1,:0,gpu:0,ac:1");
var swapped = Merge(Stock("rack:1", ""), Stock("", "rack:1"), Stock("rack:1", ""), out _, force: true);
Check("a product moving between slots lands in the new slot", (string)swapped["MegabyteHardwareStore"]!["Stock"]![1]!["ProductId"]! == "rack");
Check("slot lists compare by index, not as multisets",
    !WorldCanon.Equal(JObject.Parse(Stock("rack:1", ""))["MegabyteHardwareStore"], JObject.Parse(Stock("", "rack:1"))["MegabyteHardwareStore"], "MegabyteHardwareStore", WorldRules.Host));
var guestStock = DiffOf(Stock("rack:1", "gpu:1"), Stock("rack:1", "gpu:0"), WorldRules.GuestOutbound);
Check("a guest's slot quantity change stays command-only inside an indexed list", guestStock?["MegabyteHardwareStore"] == null);

// --- dataset buckets (keyed by domain and tier) ----------------------------------------------
var buckets = Merge("{\"DatasetBuckets\":[{\"Domain\":1,\"Tier\":0,\"Amount\":5.0},{\"Domain\":2,\"Tier\":0,\"Amount\":1.0}]}",
    "{\"DatasetBuckets\":[{\"Domain\":1,\"Tier\":0,\"Amount\":7.0},{\"Domain\":2,\"Tier\":0,\"Amount\":1.0}]}",
    "{\"DatasetBuckets\":[{\"Domain\":1,\"Tier\":0,\"Amount\":4.0},{\"Domain\":2,\"Tier\":0,\"Amount\":1.0}]}", out var cBuckets);
Check("concurrent bucket changes merge as an accumulator per domain+tier (guest +2, host -1 -> 6), no conflict",
    cBuckets == 0 && Math.Abs((double)buckets["DatasetBuckets"]![0]!["Amount"]! - 6.0) < 1e-9 && buckets["DatasetBuckets"]!.Count() == 2);
var newBucket = Merge("{\"DatasetBuckets\":[{\"Domain\":1,\"Tier\":0,\"Amount\":5.0}]}",
    "{\"DatasetBuckets\":[{\"Domain\":1,\"Tier\":0,\"Amount\":5.0},{\"Domain\":1,\"Tier\":1,\"Amount\":2.0}]}",
    "{\"DatasetBuckets\":[{\"Domain\":1,\"Tier\":0,\"Amount\":3.0}]}", out var cNewBucket);
Check("a new bucket from the guest is added next to the host's changed one", cNewBucket == 0 && newBucket["DatasetBuckets"]!.Count() == 2 && Math.Abs((double)newBucket["DatasetBuckets"]![0]!["Amount"]! - 3.0) < 1e-9);
Check("a composite key needs every part", JsonPatch.IdOf(JObject.Parse("{\"Domain\":1}"), "Domain+Tier") == null && JsonPatch.IdOf(JObject.Parse("{\"Domain\":1,\"Tier\":2}"), "Domain+Tier") == "1+2");

// --- refused inventory change undone on top of later edits --------------------------------
string Slot(string kind, string gpu) => $"{{\"Kind\":{kind},\"Gpu\":{{\"GpuPrefabId\":\"{gpu}\",\"Quantity\":1}}}}";
string Inv(int selected, params string[] slots) => $"{{\"Slots\":[{string.Join(",", slots)}],\"SelectedSlotIndex\":{selected}}}";
var emptySlot = Slot("0", "");
var invBefore = JObject.Parse(Inv(0, emptySlot, emptySlot, emptySlot, emptySlot));
var invAfterX = JObject.Parse(Inv(0, Slot("1", "gpu_tier1"), emptySlot, emptySlot, emptySlot));
var invNowXY = JObject.Parse(Inv(1, Slot("1", "gpu_tier1"), Slot("1", "gpu_tier1"), emptySlot, emptySlot));
var undone = InventoryRevert.Revert(invNowXY, invBefore, invAfterX, out var revertConflicts);
Check("a refused pickup is undone while a later pickup in another slot is kept", revertConflicts == 0
    && JToken.DeepEquals(undone["Slots"]![0], JToken.Parse(emptySlot)) && (int)undone["Slots"]![1]!["Kind"]! == 1 && (int)undone["SelectedSlotIndex"]! == 1);
var invNowDropped = JObject.Parse(Inv(0, emptySlot, emptySlot, emptySlot, emptySlot));
InventoryRevert.Revert(invNowDropped, invBefore, invAfterX, out var droppedConflicts);
Check("a refused pickup whose item was dropped again since is a conflict (resync), not a silent guess", droppedConflicts > 0);
var invDropBefore = JObject.Parse(Inv(0, Slot("1", "gpu_tier1"), emptySlot, emptySlot, emptySlot));
var invDropAfter = JObject.Parse(Inv(0, emptySlot, emptySlot, emptySlot, emptySlot));
var invDropNow = JObject.Parse(Inv(2, emptySlot, emptySlot, Slot("1", "gpu_tier2"), emptySlot));
var putBack = InventoryRevert.Revert(invDropNow, invDropBefore, invDropAfter, out var dropConflicts);
Check("a refused drop puts the item back into its slot and keeps a later pickup", dropConflicts == 0
    && (string)putBack["Slots"]![0]!["Gpu"]!["GpuPrefabId"]! == "gpu_tier1" && (string)putBack["Slots"]![2]!["Gpu"]!["GpuPrefabId"]! == "gpu_tier2");
var caseBefore = JObject.Parse("{\"Slots\":[{\"Kind\":4,\"GpuCase\":{\"CaseId\":\"c\",\"Boards\":[{\"GpuPrefabId\":\"a\"}],\"Revision\":1}}]}");
var caseAfter = JObject.Parse("{\"Slots\":[{\"Kind\":4,\"GpuCase\":{\"CaseId\":\"c\",\"Boards\":[{\"GpuPrefabId\":\"a\"},{\"GpuPrefabId\":\"b\"}],\"Revision\":2}}]}");
var caseNow = JObject.Parse("{\"Slots\":[{\"Kind\":4,\"GpuCase\":{\"CaseId\":\"c\",\"Boards\":[{\"GpuPrefabId\":\"a\"},{\"GpuPrefabId\":\"b\"},{\"GpuPrefabId\":\"c\"}],\"Revision\":3}}]}");
var caseUndone = InventoryRevert.Revert(caseNow, caseBefore, caseAfter, out var caseConflicts);
Check("a board packed by the refused patch leaves the case; one packed later stays",
    caseConflicts == 0 && string.Join(",", caseUndone["Slots"]![0]!["GpuCase"]!["Boards"]!.Select(b => (string)b["GpuPrefabId"]!)) == "a,c");
var stackNow = JObject.Parse("{\"Slots\":[{\"Kind\":3,\"InteriorFinish\":{\"FinishId\":\"f\",\"Quantity\":5}}]}");
var stackUndone = InventoryRevert.Revert(stackNow, JObject.Parse("{\"Slots\":[{\"Kind\":3,\"InteriorFinish\":{\"FinishId\":\"f\",\"Quantity\":2}}]}"),
    JObject.Parse("{\"Slots\":[{\"Kind\":3,\"InteriorFinish\":{\"FinishId\":\"f\",\"Quantity\":3}}]}"), out var stackConflicts);
Check("a stack count changed again since is shifted back by the refused amount only", stackConflicts == 0 && (int)stackUndone["Slots"]![0]!["InteriorFinish"]!["Quantity"]! == 4);

// --- command queue rules (clock injected) -------------------------------------------------
var clock = 0f;
var specs = new Dictionary<string, AissMultiplayer.Commands.CommandSpec>
{
    ["buy"] = new("buy", _ => new AissMultiplayer.Commands.CommandOutcome(true, "bought"), new[] { "HardwareLayout" }, spends: true),
    ["note"] = new("note", _ => new AissMultiplayer.Commands.CommandOutcome(true, "noted"), new[] { "HardwareLayout" }),
    ["free"] = new("free", _ => new AissMultiplayer.Commands.CommandOutcome(true, "free"), new[] { "Mails" }),
};
var queue = new AissMultiplayer.Commands.CommandQueue(() => clock, v => specs.TryGetValue(v, out var spec) ? spec : null);
var ran = new List<string>();
var answers = new List<(string Verb, bool Ok, string Message)>();
var queuedNotices = 0;
string? Busy(IReadOnlyCollection<string>? keys) => keys == null || keys.Contains("HardwareLayout") ? "host hands busy" : null;
void TickQueue(Func<IReadOnlyCollection<string>?, string?> blocked) => queue.Tick(blocked, (verb, args) => { ran.Add($"{verb}{args["n"]}"); return specs[verb].Handler(args); },
    (c, o) => answers.Add((c.Verb, o.Ok, o.Message)), (_, _) => queuedNotices++);
AissMultiplayer.Commands.PendingCommand Cmd(int player, string verb, int n) => new() { PlayerId = player, Seq = n, Verb = verb, Args = new JObject { ["n"] = n }, ReceivedAt = clock };
queue.TryEnqueue(Cmd(1, "buy", 1));
queue.TryEnqueue(Cmd(1, "free", 2));
queue.TryEnqueue(Cmd(2, "free", 3));
TickQueue(Busy);
Check("a blocked command holds back its player's later commands; another player's command passes", string.Join(",", ran) == "free3" && queue.QueuedCount == 2 && queuedNotices == 1);
TickQueue(Busy);
Check("the player is told only once that its command waits", queuedNotices == 1);
clock = AissMultiplayer.Commands.CommandQueue.StaleMoneySeconds + 1f;
TickQueue(Busy);
Check("a purchase that waited too long is refused, not charged, and the next command then runs in order",
    !ran.Contains("buy1") && answers.Any(a => a.Verb == "buy" && !a.Ok && a.Message.Contains("nothing was charged")) && ran.Last() == "free2" && queue.StaleRefused == 1);
queue.TryEnqueue(Cmd(1, "note", 4));
clock += AissMultiplayer.Commands.CommandQueue.StaleMoneySeconds + 1f;
TickQueue(Busy);
Check("a command that does not spend keeps waiting past the purchase limit", queue.QueuedCount == 1 && !ran.Contains("note4"));
TickQueue(_ => null);
Check("it runs once the host is free", ran.Last() == "note4" && queue.QueuedCount == 0);
for (var i = 0; i < AissMultiplayer.Commands.CommandQueue.MaxQueuedPerPlayer; i++)
{
    queue.TryEnqueue(Cmd(5, "note", 100 + i));
}

Check("the per-player queue is capped; another player still gets in",
    queue.TryEnqueue(Cmd(5, "note", 999)) != null && queue.TryEnqueue(Cmd(6, "note", 1000)) == null);
Check("a departed player's queued commands are purged and never run", queue.Purge(5) == AissMultiplayer.Commands.CommandQueue.MaxQueuedPerPlayer && queue.QueuedCount == 1);
TickQueue(_ => null);
Check("after the purge only the remaining player's command runs", !ran.Any(r => r.StartsWith("note1", StringComparison.Ordinal) && r.Length == 7) && ran.Last() == "note1000");


// --- round 4: max-merge records and minigame counters ------------------------------------------
var hiScore = Merge("{\"Merge2048\":{\"ManualHighScore\":100,\"PlayCount\":3}}", "{\"Merge2048\":{\"ManualHighScore\":80,\"PlayCount\":4}}",
    "{\"Merge2048\":{\"ManualHighScore\":150,\"PlayCount\":5}}", out var cHi);
Check("a lower high score never overwrites a higher one; play counts add up", (int)hiScore["Merge2048"]!["ManualHighScore"]! == 150 && (int)hiScore["Merge2048"]!["PlayCount"]! == 6 && cHi == 0);
var hiForced = Merge("{\"AppleGame\":{\"HighScore\":10}}", "{\"AppleGame\":{\"HighScore\":20}}", "{\"AppleGame\":{\"HighScore\":30}}", out var cHiF, force: true);
Check("max-merge holds even for the host's forced capture", (int)hiForced["AppleGame"]!["HighScore"]! == 30 && cHiF == 0);
var hiUp = Merge("{\"Minesweeper\":{\"AiHighScore\":10}}", "{\"Minesweeper\":{\"AiHighScore\":40}}", "{\"Minesweeper\":{\"AiHighScore\":30}}", out var cHiU);
Check("a higher high score from either side wins without a conflict", (int)hiUp["Minesweeper"]!["AiHighScore"]! == 40 && cHiU == 0);
var clears = Merge("{\"Minesweeper\":{\"AiClearCount\":2}}", "{\"Minesweeper\":{\"AiClearCount\":3}}", "{\"Minesweeper\":{\"AiClearCount\":5}}", out _);
Check("minigame clear counts never go backwards (accumulated)", (int)clears["Minesweeper"]!["AiClearCount"]! == 6);

// --- round 4: facility level and XP as one total ----------------------------------------------
int Curve(int level) => level <= 3 ? new[] { 10, 20, 30 }[level - 1] : 50;
JObject XpPatch(int lb, long xb, int la, long xa) => DiffOf($"{{\"FacilityLevel\":{lb},\"FacilityCurrentXp\":{xb}}}", $"{{\"FacilityLevel\":{la},\"FacilityCurrentXp\":{xa}}}")!;
(int, long) ApplyXp(JObject patch, string worldJson, bool force = false)
{
    var world = JObject.Parse(worldJson);
    FacilityXp.Rewrite(patch, world, Curve, 10);
    var conflicts = 0;
    foreach (var property in patch.Properties())
    {
        world[property.Name] = JsonPatch.Apply(world[property.Name], (JObject)property.Value, property.Name, WorldRules.Host, force, ref conflicts);
    }

    return ((int)world["FacilityLevel"]!, (long)world["FacilityCurrentXp"]!);
}
// Both start at level 1 with 8 XP. The guest earns 5 (levels up: 13 -> L2 with 3). The host meanwhile also levelled to L2 with 4 (earned 6).
var bothUp = ApplyXp(XpPatch(1, 8, 2, 3), "{\"FacilityLevel\":2,\"FacilityCurrentXp\":4}");
Check("both players level up at once: XP adds as a total, level derived (8+6+5=19 -> L2 with 9)", bothUp == (2, 9L));
var crossTwo = ApplyXp(XpPatch(2, 15, 3, 0), "{\"FacilityLevel\":2,\"FacilityCurrentXp\":15}");
Check("a level-up patch onto an unchanged world lands exactly on the sender's state", crossTwo == (3, 0L));
var penalty = ApplyXp(XpPatch(2, 5, 2, 0), "{\"FacilityLevel\":3,\"FacilityCurrentXp\":2}");
Check("a penalty never takes a level away (clamped at the level's start)", penalty == (3, 0L));
var xpOnly = ApplyXp(DiffOf("{\"FacilityCurrentXp\":4}", "{\"FacilityCurrentXp\":7}")!, "{\"FacilityLevel\":1,\"FacilityCurrentXp\":9}");
Check("an XP-only patch that crosses the threshold on the merged total levels up (9+3=12 -> L2 with 2)", xpOnly == (2, 2L));
var capped = ApplyXp(XpPatch(1, 0, 1, 9), "{\"FacilityLevel\":10,\"FacilityCurrentXp\":45}", force: true);
Check("the level cap holds XP below the next level", capped == (10, 49L));
Check("a patch without level or XP is left alone", !FacilityXp.Rewrite(new JObject { ["WalletBalance"] = new JObject() }, new JObject(), Curve, 10));

// --- round 4: command leases (sign permit two-phase) ------------------------------------------
var leases = new AissMultiplayer.Commands.LeaseBook();
var refunds = 0;
AissMultiplayer.Commands.CommandLease Lease(int player, float expires = 100f) => new() { PlayerId = player, Verb = "sign.permit", ConfirmKeys = new[] { "StorefrontSignDesign", "CompanyName" }, Refund = () => refunds++, ExpiresAt = expires };
leases.Add(Lease(1));
leases.Add(Lease(2));
Check("a patch touching another key does not confirm a lease", leases.Confirm(1, new[] { "WalletBalance" }) == 0 && leases.OpenCount == 2);
Check("the player's design patch confirms exactly one lease, no refund", leases.Confirm(1, new[] { "StorefrontSignDesign" }) == 1 && leases.OpenCount == 1 && refunds == 0);
Check("another player's patch never confirms someone else's lease", leases.Confirm(3, new[] { "StorefrontSignDesign" }) == 0);
Check("a departed player's open lease is refunded once", leases.RemovePlayer(2).Count == 1 && refunds == 1 && leases.RemovePlayer(2).Count == 0 && refunds == 1);
leases.Add(Lease(4));
leases.Add(Lease(4));
Check("releasing gives back one lease of that verb", leases.Release(4, "sign.permit").Count == 1 && refunds == 2 && leases.OpenCount == 1);
leases.Add(Lease(5, expires: 10f));
Check("an expired lease is refunded; a fresh one is not", leases.Expire(20f).Count == 1 && refunds == 3 && leases.OpenCount == 1 && leases.Expire(20f).Count == 0);
Check("lease counters add up (every lease ends exactly once)", leases.Confirmed == 1 && leases.Refunded == 3);

// --- round 4: atomic simulation slices --------------------------------------------------------
var simGroups = SimulationSlices.Build(new (string, IEnumerable<string>)[] { ("econ", new[] { "WalletBalance", "DatasetPacks" }), ("svc", new[] { "Services", "BillboardAdvertisements" }), ("dup", new[] { "Services" }) }, new[] { "AiLab", "UsbHubPowerStates" });
Check("groups are disjoint, empty duplicates dropped, data-only fields grouped last",
    simGroups.Count == 3 && simGroups[2].Id == SimulationSlices.DataOnlyId && simGroups.SelectMany(g => g.Keys).Distinct().Count() == simGroups.Sum(g => g.Keys.Count));
var slices = new SimulationSlices(5f);
slices.SetGroups(simGroups);
slices.Reset(0f);
var handed = new List<string>();
for (var frame = 0; frame < 6; frame++)
{
    var g = slices.Next(0.1f + frame * 0.033f);
    if (g != null)
    {
        handed.Add(g.Id);
    }
}

Check("one group per frame, each group once per cycle, then nothing until the next cycle", string.Join(",", handed) == "econ,svc,data-only" && slices.CyclesStarted == 1);
Check("the next cycle starts after the period", slices.Next(2f) == null && slices.Next(5.2f)?.Id == "econ" && slices.CyclesStarted == 2);
Check("a participant group with a pending field is held back whole (it writes all its fields at once)",
    SimulationSlices.Capturable(simGroups[0], new List<string> { "DatasetPacks" }, Array.Empty<string>()).Count == 0);
Check("a data-only group holds back only the settling field", string.Join(",", SimulationSlices.Capturable(simGroups[2], new List<string>(), new[] { "AiLab" })) == "UsbHubPowerStates");

// --- round 4: targeted economy restores --------------------------------------------------------
var economyKeys = WorldOwners.KeysOf(new[] { WorldKeys.EconomyParticipant });
Check("every economy field has a targeted slice (no full economy restore after join)", EconomySlicePlan.Uncovered(economyKeys).Count == 0);
var minigamePlan = EconomySlicePlan.Plan(new[] { "WalletBalance", "DatasetBuckets", "DatasetPacks", "BronzeDatasetAmount", "DailyCollectedDataMb" }, out _);
Check("a minigame's dataset gain is a dataset + scalar slice, no grid or coin work", minigamePlan != null && minigamePlan.SetEquals(new[] { EconomySlice.Scalar, EconomySlice.Datasets }));
var miningPlan = EconomySlicePlan.Plan(new[] { "MiningCoinStates", "MiningAssignedRackIds" }, out _);
Check("a mining change touches only the coin and rack slices", miningPlan != null && miningPlan.SetEquals(new[] { EconomySlice.Coins, EconomySlice.RackAssignments }));
Check("an unknown economy field falls back to the full restore (and is named)", EconomySlicePlan.Plan(new[] { "WalletBalance", "SomethingNew" }, out var unknownKeys) == null && unknownKeys.Single() == "SomethingNew");

// --- round 4: box matching and frame budget ----------------------------------------------------
var boxScene = new List<AissMultiplayer.Hardware.Incremental.BoxMatch.Candidate>
{
    new("a", 0, 0, 0), new("a", 2, 0, 0), new("b", 0.1, 0, 0), new("a", 10, 0, 0),
};
var claimed = new bool[boxScene.Count];
Check("box matching takes the nearest box of the same identity (not the closer box of another kind)", AissMultiplayer.Hardware.Incremental.BoxMatch.Nearest(boxScene, claimed, "a", 0.15, 0, 0) == 0);
claimed[0] = true;
Check("a claimed box is not matched twice; the next nearest within 3 m is taken", AissMultiplayer.Hardware.Incremental.BoxMatch.Nearest(boxScene, claimed, "a", 0.15, 0, 0) == 1);
claimed[1] = true;
Check("nothing within 3 m: no match (a box 10 m away is a different box)", AissMultiplayer.Hardware.Incremental.BoxMatch.Nearest(boxScene, claimed, "a", 0.15, 0, 0) == -1);
Check("a removal of a box already gone is satisfied when the scene has no more of that kind than the target",
    AissMultiplayer.Hardware.Incremental.BoxMatch.RemovalSatisfied(1, 1) && !AissMultiplayer.Hardware.Incremental.BoxMatch.RemovalSatisfied(2, 1));
var budget = new AissMultiplayer.Hardware.Incremental.FrameBudget(4.0);
Check("the first step of a frame always runs, even an unknown or expensive one", budget.MayStart("AddBox", 0, 0));
Check("an unmeasured kind never shares a frame", !budget.MayStart("AddBox", 0.5, 1));
budget.Record("Pin", 0.4);
budget.Record("AddBox", 30);
Check("cheap measured steps fill the frame up to the budget", budget.MayStart("Pin", 3.0, 3) && !budget.MayStart("Pin", 3.8, 4));
Check("an expensive measured step waits for the top of the next frame", !budget.MayStart("AddBox", 0.4, 1) && budget.MayStart("AddBox", 0, 0));

// --- round 4: hardware plans as sliced jobs ------------------------------------------------------
JObject Box(double x, string product = "gpu_tier1", bool opened = false) => new()
{
    ["ProductIds"] = new JArray(product), ["IsGpuBoardStockBox"] = false, ["IsOpened"] = opened, ["IsPlaceableRepack"] = false, ["Position"] = Pose(x),
    ["Rotation"] = new JObject { ["x"] = 0.0, ["y"] = 0.0, ["z"] = 0.0, ["w"] = 1.0 }, ["WorkbenchBoxDockPath"] = "",
};
var boxCarried = PlanOf(Hw(Array.Empty<JObject>(), Array.Empty<JObject>(), boxes: new[] { Box(1), Box(5, "gpu_tier2") }), Hw(Array.Empty<JObject>(), Array.Empty<JObject>(), boxes: new[] { Box(4), Box(5, "gpu_tier2") }));
Check("a box carried elsewhere is one move (placed again, not destroyed and respawned)", boxCarried.FallbackReason == null && boxCarried.Ops.Count == 1 && boxCarried.Ops[0].Kind == AissMultiplayer.Hardware.Incremental.HardwareOpKind.MoveBox);
var boxOpened = PlanOf(Hw(Array.Empty<JObject>(), Array.Empty<JObject>(), boxes: new[] { Box(1) }), Hw(Array.Empty<JObject>(), Array.Empty<JObject>(), boxes: new[] { Box(1, opened: true) }));
Check("a box whose content or state changed is still removed and respawned", Ops(boxOpened, AissMultiplayer.Hardware.Incremental.HardwareOpKind.RemoveBox) == 1 && Ops(boxOpened, AissMultiplayer.Hardware.Incremental.HardwareOpKind.AddBox) == 1);
var slicedRack = AissMultiplayer.Hardware.Incremental.HardwareDiff.Plan(baseHw, Hw(new[] { Placeable("r1", 0), Placeable("r2", 2), Placeable("r3", 4) },
    new[] { Rack("r1", 0, Gpu(0)), Rack("r2", 2, Gpu(0), Gpu(1)), Rack("r3", 4, Gpu(0), Gpu(1), Gpu(2)) }), sliced: true);
Check("sliced: a new rack is rebuilt without GPUs, then each GPU is its own slot addition after the rebuild",
    slicedRack.FallbackReason == null && Ops(slicedRack, AissMultiplayer.Hardware.Incremental.HardwareOpKind.RebuildRack) == 1 && Ops(slicedRack, AissMultiplayer.Hardware.Incremental.HardwareOpKind.AddRackGpu) == 3
    && ((JArray)slicedRack.Ops.First(o => o.Kind == AissMultiplayer.Hardware.Incremental.HardwareOpKind.RebuildRack).After!["InstalledGpus"]!).Count == 0
    && slicedRack.Ops.ToList().FindIndex(o => o.Kind == AissMultiplayer.Hardware.Incremental.HardwareOpKind.RebuildRack) < slicedRack.Ops.ToList().FindIndex(o => o.Kind == AissMultiplayer.Hardware.Incremental.HardwareOpKind.AddRackGpu));
var bigBefore = Hw(Array.Empty<JObject>(), Array.Empty<JObject>(), boxes: Enumerable.Range(0, 20).Select(i => Box(i * 10)).ToArray());
var bigAfter = Hw(Array.Empty<JObject>(), Array.Empty<JObject>(), boxes: Enumerable.Range(0, 20).Select(i => Box(i * 10, "gpu_tier3")).ToArray());
Check("unsliced, a change of most objects still falls back to the full restore", PlanOf(bigBefore, bigAfter).FallbackReason != null);
Check("sliced, the same change is just a longer job (no size fallback)", AissMultiplayer.Hardware.Incremental.HardwareDiff.Plan(bigBefore, bigAfter, sliced: true).FallbackReason == null);


// --- round 4: command queue context and settle-only dependencies --------------------------------
var seenPlayer = -1;
var ctxQueue = new AissMultiplayer.Commands.CommandQueue(() => 0f, v => new AissMultiplayer.Commands.CommandSpec(v, _ => new AissMultiplayer.Commands.CommandOutcome(true, "ok"), null));
ctxQueue.TryEnqueue(new AissMultiplayer.Commands.PendingCommand { PlayerId = 7, Seq = 1, Verb = "x", Args = new JObject() });
ctxQueue.Tick(_ => null, (_, _) => { seenPlayer = ctxQueue.Current?.PlayerId ?? -2; return new AissMultiplayer.Commands.CommandOutcome(true, "ok"); }, (_, _) => { }, (_, _) => { });
Check("a running handler sees whose command it is; nobody's afterwards", seenPlayer == 7 && ctxQueue.Current == null);
var none = Array.Empty<string>();
Check("a settle-only dependency does not wait for a value queued behind busy hands",
    AissMultiplayer.Commands.CommandQueue.Blocking(new[] { "MegabyteHardwareStore", "~HardwareLayout" }, new List<string> { "HardwareLayout" }, none) == null);
Check("a settle-only dependency waits while the field is being applied (a job or a settle)",
    AissMultiplayer.Commands.CommandQueue.Blocking(new[] { "MegabyteHardwareStore", "~HardwareLayout" }, new List<string>(), new[] { "HardwareLayout" }) == "HardwareLayout");
Check("a plain dependency waits for a pending value", AissMultiplayer.Commands.CommandQueue.Blocking(new[] { "WalletBalance" }, new List<string> { "WalletBalance" }, none) == "WalletBalance");
Check("no dependency list waits for anything pending", AissMultiplayer.Commands.CommandQueue.Blocking(null, new List<string> { "Mails" }, none) == "Mails");

// --- round 4: box move pairing takes the closest pairs first -------------------------------------
var twoMoved = PlanOf(Hw(Array.Empty<JObject>(), Array.Empty<JObject>(), boxes: new[] { Box(0), Box(1) }), Hw(Array.Empty<JObject>(), Array.Empty<JObject>(), boxes: new[] { Box(1.3), Box(10) }));
var shortMove = twoMoved.Ops.FirstOrDefault(o => (double)o.After!["Position"]!["x"]! == 1.3);
Check("two identical boxes moved: the box that moved least keeps its identity (closest pairs first)",
    twoMoved.Ops.Count == 2 && twoMoved.Ops.All(o => o.Kind == AissMultiplayer.Hardware.Incremental.HardwareOpKind.MoveBox) && shortMove != null && (double)shortMove.Before!["Position"]!["x"]! == 1.0);
Check("box identity ignores product order and pose, not the open state",
    AissMultiplayer.Hardware.Incremental.HardwareIdentity.BoxIdentity(new JObject { ["ProductIds"] = new JArray("b", "a"), ["Position"] = Pose(1) })
        == AissMultiplayer.Hardware.Incremental.HardwareIdentity.BoxIdentity(new JObject { ["ProductIds"] = new JArray("a", "b"), ["Position"] = Pose(9) })
    && AissMultiplayer.Hardware.Incremental.HardwareIdentity.BoxIdentity(Box(0)) != AissMultiplayer.Hardware.Incremental.HardwareIdentity.BoxIdentity(Box(0, opened: true)));

Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
return failures;
