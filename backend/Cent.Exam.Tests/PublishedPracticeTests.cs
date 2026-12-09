using System.Text.Json;
using Cent.Module;
using Cent.Module.Curriculum;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Cent.Exam.Tests;

public sealed class PublishedPracticeTests
{
    [Fact]
    public async Task Published_manual_practice_obeys_access_topic_and_publication_and_freezes_issued_content()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ReleaseTestContext(new DbContextOptionsBuilder<CentDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        await new CentCurriculumImporter(db).Import(includeReviewed: false);
        await db.Questions.ExecuteUpdateAsync(q => q.SetProperty(x => x.Active, false));
        var topic = await db.Topics.FirstAsync(t => t.CourseCode == "math");
        var otherTopic = await db.Topics.FirstAsync(t => t.CourseCode == "math" && t.ChapterId != topic.ChapterId);
        CentQuestion Item(Guid? topicId, bool active = true, string kind = "practice", string? importKey = null) => new() {
            Subject = "math", TopicId = topicId, Topic = topic.Title, Active = active, Kind = kind,
            ImportKey = importKey, Text = "Verified source question", OptionsJson = """["One","Two","Three"]""",
            CorrectAnswer = 1, Explanation = "Original verified solution"
        };
        var accepted = Item(topic.Id);
        const string image = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4//8/AAX+Av4N70a4AAAAAElFTkSuQmCC";
        accepted.ImageFile = image;
        db.AddRange(accepted, Item(topic.Id, active: false), Item(otherTopic.Id), Item(topic.Id, kind: "simulator"),
            Item(topic.Id, importKey: "unreviewed-release-item"), Item(null));
        var user = new CentUser { Email = "pdf-practice@example.invalid", NormalizedEmail = "PDF-PRACTICE@EXAMPLE.INVALID" };
        var training = (await db.Courses.SingleAsync(c => c.Code == "math")).TrainingId!.Value;
        var product = new CentProduct { Title = "Isolated practice fixture", Kind = "TRAINING", TrainingId = training, PriceRial = 1 };
        db.AddRange(user, product);
        await db.SaveChangesAsync();
        var practice = new CentPractice(db, new CentAccess(db));
        Assert.Equal(403, (await Assert.ThrowsAsync<CentException>(() => practice.Start(user.Id, "practice", Guid.NewGuid(), default,
            "math", topic.Id, "passage-v1"))).Status);
        var order = new CentOrder { UserId = user.Id, ProductId = product.Id, RequestId = Guid.NewGuid(), Kind = "TRAINING", Status = "PAID" };
        db.Orders.Add(order); await db.SaveChangesAsync();
        db.Entitlements.Add(new CentEntitlement { UserId = user.Id, OrderId = order.Id, Kind = "TRAINING", TrainingId = training,
            StartsAt = DateTimeOffset.UtcNow.AddMinutes(-1) });
        await db.SaveChangesAsync();
        var request = Guid.NewGuid();
        JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var started = Json(await practice.Start(user.Id, "practice", request, default, "math", topic.Id, "passage-v1"));
        var issued = Assert.Single(started.GetProperty("questions").EnumerateArray());
        Assert.Equal(accepted.Id, issued.GetProperty("id").GetGuid());
        Assert.Equal(image, issued.GetProperty("imageFile").GetString());
        var learning = new CentLearning(db);
        Assert.Empty(await learning.PracticedChapters(user.Id, default));
        var chapterAttempt = Json(await practice.Start(user.Id, "practice", Guid.NewGuid(), default, "math",
            contentContract: "passage-v1", chapterId: topic.ChapterId));
        Assert.Equal(accepted.Id, Assert.Single(chapterAttempt.GetProperty("questions").EnumerateArray()).GetProperty("id").GetGuid());
        await practice.Submit(user.Id, chapterAttempt.GetProperty("id").GetGuid(), new(), default);
        Assert.Empty(await learning.PracticedChapters(user.Id, default));
        Assert.Equal(400, (await Assert.ThrowsAsync<CentException>(() => practice.Start(user.Id, "practice", Guid.NewGuid(), default,
            "physics", contentContract: "passage-v1", chapterId: topic.ChapterId))).Status);
        Assert.DoesNotContain("correctAnswer", started.GetRawText());
        Assert.DoesNotContain("explanation", started.GetRawText());
        accepted.Active = false; accepted.Text = "Subsequent editorial revision"; accepted.CorrectAnswer = 0;
        accepted.Explanation = "Subsequent solution"; accepted.ImageFile = null; await db.SaveChangesAsync();
        Assert.Equal(started.GetRawText(), Json(await practice.Start(user.Id, "practice", request, default,
            "math", topic.Id, "passage-v1")).GetRawText());
        var attemptId = started.GetProperty("id").GetGuid();
        Assert.Equal(started.GetRawText(), Json(await practice.Resume(user.Id, attemptId, default)).GetRawText());
        Assert.Equal(404, (await Assert.ThrowsAsync<CentException>(() => practice.Resume(Guid.NewGuid(), attemptId, default))).Status);
        var outcome = Json(await practice.Submit(user.Id, started.GetProperty("id").GetGuid(), new() { [accepted.Id] = 1 }, default));
        Assert.Equal(100, outcome.GetProperty("result").GetProperty("percentage").GetInt32());
        Assert.Equal(new[] { topic.ChapterId }, await learning.PracticedChapters(user.Id, default));
        Assert.Empty(await learning.PracticedChapters(Guid.NewGuid(), default));
        var reviewed = Assert.Single(outcome.GetProperty("review").EnumerateArray());
        Assert.Equal("Original verified solution", reviewed.GetProperty("explanation").GetString());
        Assert.Equal(image, reviewed.GetProperty("imageFile").GetString());
        Assert.Equal(404, (await Assert.ThrowsAsync<CentException>(() => practice.Resume(user.Id, attemptId, default))).Status);
        Assert.Equal("exam_not_ready", (await Assert.ThrowsAsync<CentException>(() => practice.Start(user.Id, "practice", Guid.NewGuid(), default,
            "math", topic.Id, "passage-v1"))).Code);
    }
}
