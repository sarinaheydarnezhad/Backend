using System.Text.Json;
using Cent.Module;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Cent.Exam.Tests;

public sealed class ChapterPracticeTests
{
    [Theory]
    [InlineData("biology")]
    [InlineData("math")]
    [InlineData("physics")]
    [InlineData("logic")]
    public async Task Chapter_union_includes_direct_and_topic_questions_once_and_specific_topic_is_exact(string subject)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ReleaseTestContext(new DbContextOptionsBuilder<CentDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        await new CentCurriculumImporter(db).Import(includeReviewed: false);
        await db.Questions.ExecuteUpdateAsync(q => q.SetProperty(x => x.Active, false));
        var topic = await db.Topics.FirstAsync(t => t.CourseCode == subject);
        var other = await db.Topics.FirstAsync(t => t.CourseCode == subject && t.ChapterId != topic.ChapterId);
        CentQuestion Item(Guid? topicId, Guid? chapterId, bool active = true, string kind = "practice") => new() {
            Subject = subject, TopicId = topicId, ChapterId = chapterId, Topic = "Original lesson classification",
            Text = "Verified fixture", OptionsJson = """["one","two","three"]""", CorrectAnswer = 1,
            Kind = kind, Active = active
        };
        var direct = Enumerable.Range(0, 23).Select(_ => Item(null, topic.ChapterId)).ToArray();
        var topicOnly = Item(topic.Id, null);
        var bothLinks = Item(topic.Id, topic.ChapterId);
        db.AddRange(direct); db.AddRange(topicOnly, bothLinks,
            Item(other.Id, other.ChapterId), Item(null, topic.ChapterId, active: false),
            Item(topic.Id, topic.ChapterId, kind: "simulator"), Item(null, null));
        var user = new CentUser { Email = "chapter@example.invalid", NormalizedEmail = "CHAPTER@EXAMPLE.INVALID" };
        var training = (await db.Courses.SingleAsync(c => c.Code == subject)).TrainingId!.Value;
        var product = new CentProduct { Title = "Chapter fixture", Kind = "TRAINING", TrainingId = training, PriceRial = 1 };
        db.AddRange(user, product); await db.SaveChangesAsync();
        var order = new CentOrder { UserId = user.Id, ProductId = product.Id, RequestId = Guid.NewGuid(), Kind = "TRAINING", Status = "PAID" };
        db.Orders.Add(order); await db.SaveChangesAsync();
        db.Entitlements.Add(new CentEntitlement { UserId = user.Id, OrderId = order.Id, Kind = "TRAINING", TrainingId = training,
            StartsAt = DateTimeOffset.UtcNow.AddMinutes(-1) });
        await db.SaveChangesAsync();
        var service = new CentPractice(db, new CentAccess(db));
        JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var request = Guid.NewGuid();
        var all = Json(await service.Start(user.Id, "practice", request, default, subject, contentContract: "passage-v1", chapterId: topic.ChapterId));
        var ids = all.GetProperty("questions").EnumerateArray().Select(q => q.GetProperty("id").GetGuid()).ToArray();
        Assert.Equal(25, ids.Length);
        Assert.Equal(ids.Length, ids.Distinct().Count());
        Assert.Equal(direct.Select(q => q.Id).Append(topicOnly.Id).Append(bothLinks.Id).Order(), ids.Order());
        Assert.Equal(all.GetRawText(), Json(await service.Start(user.Id, "practice", request, default, subject,
            contentContract: "passage-v1", chapterId: topic.ChapterId)).GetRawText());
        var specific = Json(await service.Start(user.Id, "practice", Guid.NewGuid(), default, subject, topic.Id, "passage-v1", chapterId: topic.ChapterId));
        Assert.Equal(new[] { topicOnly.Id, bothLinks.Id }.Order(), specific.GetProperty("questions").EnumerateArray().Select(q => q.GetProperty("id").GetGuid()).Order());
        Assert.Equal(400, (await Assert.ThrowsAsync<CentException>(() => service.Start(user.Id, "practice", Guid.NewGuid(), default,
            subject, other.Id, "passage-v1", chapterId: topic.ChapterId))).Status);
        await service.Submit(user.Id, all.GetProperty("id").GetGuid(), new() { [direct[0].Id] = 1 }, default);
        Assert.Contains(topic.ChapterId, await new CentLearning(db).PracticedChapters(user.Id, default));
    }
}
