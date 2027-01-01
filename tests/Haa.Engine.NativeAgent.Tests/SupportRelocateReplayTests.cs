using Haa.Engine.Maa;
using Haa.Engine.NativeAgent.Actions;

namespace Haa.Engine.NativeAgent.Tests;

/// <summary>
/// Deterministic replay of the exact UtilsOCR all_results captured from the live
/// 2027-01-01 17:36:08 relocate frame (run_712d23d4, task 200000001): the winner card
/// "7久之" (Level 90 / HP 12590 / ATK 7473) must parse out of ParseOcrPageCards so
/// RelocateSelectedBox can match it. This locks the OCR->card pipeline against
/// geometry regressions without needing a device.
/// </summary>
internal static class SupportRelocateReplayTests
{
    public static void Register(List<(string Name, Func<Task> Body)> tests)
    {
        tests.Add(("Wave3B: SelectSupport relocate-frame OCR replay parses the winner card from live capture", TestRelocateFrameReplayAsync));
    }

    private static List<MaaOcrItem> LiveRelocateItems() =>
    [
        new MaaOcrItem("鲸光", new MaaRect(45, 194, 86, 47), 0.99f),
        new MaaOcrItem("Alice", new MaaRect(47, 527, 98, 37), 0.99f),
        new MaaOcrItem("7久之", new MaaRect(53, 365, 155, 35), 0.99f),
        new MaaOcrItem("103", new MaaRect(53, 437, 68, 37), 0.99f),
        new MaaOcrItem("75", new MaaRect(64, 276, 46, 33), 0.99f),
        new MaaOcrItem("99", new MaaRect(64, 604, 46, 32), 0.99f),
        new MaaOcrItem("RANK", new MaaRect(65, 252, 43, 18), 0.99f),
        new MaaOcrItem("RANK", new MaaRect(65, 416, 43, 18), 0.99f),
        new MaaOcrItem("", new MaaRect(66, 696, 11, 7), 0.99f),
        new MaaOcrItem("RANK", new MaaRect(67, 581, 39, 15), 0.99f),
        new MaaOcrItem("1-", new MaaRect(74, 694, 28, 11), 0.99f),
        new MaaOcrItem("", new MaaRect(99, 693, 14, 11), 0.99f),
        new MaaOcrItem("在5分钟内", new MaaRect(185, 614, 82, 18), 0.99f),
        new MaaOcrItem("最后登录", new MaaRect(188, 422, 74, 21), 0.99f),
        new MaaOcrItem("最后登录", new MaaRect(190, 260, 72, 18), 0.99f),
        new MaaOcrItem("最后登录", new MaaRect(190, 588, 72, 18), 0.99f),
        new MaaOcrItem("6小时前", new MaaRect(192, 285, 68, 21), 0.99f),
        new MaaOcrItem("6小时前", new MaaRect(192, 449, 68, 21), 0.99f),
        new MaaOcrItem("+25", new MaaRect(382, 261, 72, 38), 0.99f),
        new MaaOcrItem("+25", new MaaRect(383, 426, 70, 36), 0.99f),
        new MaaOcrItem("+10", new MaaRect(384, 592, 70, 33), 0.99f),
        new MaaOcrItem("NU", new MaaRect(519, 696, 72, 10), 0.99f),
        new MaaOcrItem("太大大大大", new MaaRect(530, 624, 63, 11), 0.99f),
        new MaaOcrItem("DWL", new MaaRect(609, 691, 105, 17), 0.99f),
        new MaaOcrItem("HP", new MaaRect(730, 419, 38, 27), 0.99f),
        new MaaOcrItem("ATK", new MaaRect(731, 288, 45, 22), 0.99f),
        new MaaOcrItem("ATK", new MaaRect(731, 451, 45, 23), 0.99f),
        new MaaOcrItem("ATK", new MaaRect(731, 615, 44, 23), 0.99f),
        new MaaOcrItem("HP", new MaaRect(732, 585, 35, 23), 0.99f),
        new MaaOcrItem("Level", new MaaRect(733, 525, 58, 24), 0.99f),
        new MaaOcrItem("Skill/s.A.Lv 100/21", new MaaRect(733, 557, 152, 20), 0.99f),
        new MaaOcrItem("Level", new MaaRect(734, 198, 57, 22), 0.99f),
        new MaaOcrItem("Skill/S.A.Lv", new MaaRect(734, 230, 78, 18), 0.99f),
        new MaaOcrItem("HP", new MaaRect(734, 258, 33, 22), 0.99f),
        new MaaOcrItem("Level", new MaaRect(734, 363, 56, 21), 0.99f),
        new MaaOcrItem("Skill/S.A.Lv", new MaaRect(734, 394, 78, 18), 0.99f),
        new MaaOcrItem("Level", new MaaRect(734, 691, 55, 18), 0.99f),
        new MaaOcrItem("12590", new MaaRect(829, 424, 56, 18), 0.99f),
        new MaaOcrItem("70/70", new MaaRect(830, 198, 57, 22), 0.99f),
        new MaaOcrItem("90/90", new MaaRect(830, 362, 56, 22), 0.99f),
        new MaaOcrItem("70/70", new MaaRect(830, 526, 56, 22), 0.99f),
        new MaaOcrItem("60/70", new MaaRect(830, 691, 57, 18), 0.99f),
        new MaaOcrItem("100/1", new MaaRect(831, 229, 55, 21), 0.99f),
        new MaaOcrItem("100/1", new MaaRect(831, 393, 55, 21), 0.99f),
        new MaaOcrItem("8499", new MaaRect(837, 259, 49, 19), 0.99f),
        new MaaOcrItem("7473", new MaaRect(837, 452, 51, 22), 0.99f),
        new MaaOcrItem("9232", new MaaRect(837, 586, 50, 22), 0.99f),
        new MaaOcrItem("5148", new MaaRect(838, 290, 47, 19), 0.99f),
        new MaaOcrItem("4247", new MaaRect(838, 617, 48, 19), 0.99f),
        new MaaOcrItem("SKIu", new MaaRect(895, 549, 33, 37), 0.99f),
        new MaaOcrItem("SO", new MaaRect(900, 226, 26, 28), 0.99f),
        new MaaOcrItem("SO", new MaaRect(900, 390, 26, 28), 0.99f),
        new MaaOcrItem("HP", new MaaRect(901, 582, 24, 31), 0.99f),
        new MaaOcrItem("ARK", new MaaRect(901, 614, 26, 29), 0.99f),
        new MaaOcrItem("o", new MaaRect(904, 199, 18, 20), 0.99f),
        new MaaOcrItem("O", new MaaRect(905, 259, 16, 13), 0.99f),
        new MaaOcrItem("HP", new MaaRect(905, 271, 15, 8), 0.99f),
        new MaaOcrItem("HP", new MaaRect(905, 436, 16, 7), 0.99f),
        new MaaOcrItem("o", new MaaRect(905, 527, 16, 22), 0.99f),
        new MaaOcrItem("O", new MaaRect(905, 690, 14, 16), 0.99f),
        new MaaOcrItem("", new MaaRect(906, 454, 17, 17), 0.99f),
        new MaaOcrItem("O", new MaaRect(907, 291, 14, 14), 0.99f),
        new MaaOcrItem("0", new MaaRect(907, 426, 13, 9), 0.99f),
        new MaaOcrItem("2000", new MaaRect(931, 455, 52, 21), 0.99f),
        new MaaOcrItem("2000", new MaaRect(935, 425, 47, 19), 0.99f),
        new MaaOcrItem("626", new MaaRect(938, 260, 41, 22), 0.99f),
        new MaaOcrItem("643", new MaaRect(939, 292, 39, 19), 0.99f),
        new MaaOcrItem("20", new MaaRect(946, 363, 26, 20), 0.99f),
        new MaaOcrItem("10", new MaaRect(948, 394, 24, 19), 0.99f),
        new MaaOcrItem("5", new MaaRect(951, 198, 16, 21), 0.99f),
        new MaaOcrItem("0", new MaaRect(951, 231, 14, 17), 0.99f),
        new MaaOcrItem("0", new MaaRect(954, 530, 8, 12), 0.99f),
        new MaaOcrItem("0", new MaaRect(954, 561, 7, 13), 0.99f),
        new MaaOcrItem("0", new MaaRect(954, 592, 9, 13), 0.99f),
        new MaaOcrItem("0", new MaaRect(954, 623, 8, 11), 0.99f),
    ];

    private static async Task TestRelocateFrameReplayAsync()
    {
        var (cards, fingerprints) = SelectSupportAction.ParseOcrPageCards(
            LiveRelocateItems(),
            activeElement: "default",
            pageOffset: 0,
            globalIdxStart: 0,
            info1Mode: false,
            useTypeB: false,
            arName: null,
            context: null!,
            frame: default!);

        var summary = string.Join("; ", cards.Select(c => $"{c.PlayerName}/lv{c.Level}/hp{c.Hp}/atk{c.Atk}"));
        Assert.Equal(3, cards.Count, $"expected 3 cards, got {cards.Count}: {summary}");
        Assert.Equal(3, fingerprints.Count);

        var winner = cards.FirstOrDefault(c => c.PlayerName == "7久之")
            ?? throw new Exception($"winner card missing: {summary}");
        Assert.Equal(90, winner.Level, $"winner Level: {summary}");
        Assert.Equal(12590, winner.Hp, $"winner HP: {summary}");
        Assert.Equal(7473, winner.Atk, $"winner ATK: {summary}");
        Assert.Equal(103, winner.Rank ?? 0, $"winner Rank: {summary}");

        await Task.CompletedTask;
    }
}
