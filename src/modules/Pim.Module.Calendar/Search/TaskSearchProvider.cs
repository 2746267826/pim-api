using Microsoft.EntityFrameworkCore;
using Pim.Core.Modules;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Module.Calendar.Entities;

namespace Pim.Module.Calendar.Search;

public sealed class TaskSearchProvider(PimDbContext db, ICurrentUserService currentUser) :
    ISearchProvider, ISearchIndexProvider
{
    public string Domain => "task";

    public async Task<SearchProviderResponse> SearchAsync(SearchProviderQuery query, CancellationToken ct)
    {
        var userId = currentUser.UserId;
        if (userId is null) return new SearchProviderResponse(Domain, 0, Array.Empty<SearchResult>());

        var tasks = await db.Set<TaskEntity>()
            .AsNoTracking()
            .Where(task => task.UserId == userId && task.DeletedAt == null)
            .Include(task => task.ChecklistItems.Where(item =>
                item.UserId == userId && item.DeletedAt == null))
            .Include(task => task.TaskBook)
            .ToListAsync(ct);

        var matches = new List<SearchResult>();
        foreach (var task in tasks)
        {
            var fields = new List<SearchField>
            {
                new("title", "标题", task.Title, 70),
                new("description", "描述", task.Description ?? string.Empty, 35)
            };
            var checklist = task.ChecklistItems
                .OrderBy(item => item.SortOrder)
                .ThenBy(item => item.Id)
                .ToArray();
            for (var index = 0; index < checklist.Length; index++)
                fields.Add(new("checklist", "清单", checklist[index].Title, 40, index + 1,
                    checklist[index].Id.ToString("D")));
            if (task.TaskBook is { DeletedAt: null } taskBook && taskBook.UserId == userId &&
                !string.IsNullOrWhiteSpace(taskBook.Name))
                fields.Add(new("taskBook", "任务本", taskBook.Name, 45));
            if (task.Due is { } due)
                fields.Add(new("due", "截止时间", SearchScoring.DateText(due), 25));
            var schedule = SearchScoring.ScheduleText(
                task.DtStart, task.PlannedEnd, task.EstimatedDuration, task.MinimumSegment);
            if (!string.IsNullOrWhiteSpace(schedule))
                fields.Add(new("schedule", "安排", schedule, 30));

            var match = SearchScoring.Match(fields, query);
            if (!match.Matches) continue;

            matches.Add(new SearchResult(
                "calendar",
                "task",
                task.Id.ToString("D"),
                task.Title,
                SearchScoring.Snippet(fields, query.Terms),
                $"/tasks?task={task.Id:D}",
                Domain: Domain,
                Score: match.Score,
                MatchedFields: match.MatchedFields,
                FieldLocations: match.FieldLocations,
                SourceState: "server",
                UpdatedAt: task.UpdatedAt,
                CreatedAt: task.CreatedAt,
                SortKey: $"{Domain}|{task.Id:D}"));
        }

        return new SearchProviderResponse(Domain, matches.Count, matches);
    }

    public async Task<IReadOnlyList<SearchIndexDocument>> BuildIndexAsync(
        Guid ownerId, CancellationToken ct)
    {
        var tasks = await db.Set<TaskEntity>()
            .AsNoTracking()
            .Where(task => task.UserId == ownerId && task.DeletedAt == null)
            .Include(task => task.ChecklistItems.Where(item =>
                item.UserId == ownerId && item.DeletedAt == null))
            .Include(task => task.TaskBook)
            .ToListAsync(ct);

        return tasks.Select(task =>
        {
            var fields = new List<SearchField>
            {
                new("title", "标题", task.Title, 70),
                new("description", "描述", task.Description ?? string.Empty, 35)
            };
            var checklist = task.ChecklistItems
                .OrderBy(item => item.SortOrder)
                .ThenBy(item => item.Id)
                .ToArray();
            for (var index = 0; index < checklist.Length; index++)
                fields.Add(new SearchField("checklist", "清单", checklist[index].Title, 40,
                    index + 1, checklist[index].Id.ToString("D")));
            if (task.TaskBook is { DeletedAt: null } taskBook && taskBook.UserId == ownerId &&
                !string.IsNullOrWhiteSpace(taskBook.Name))
                fields.Add(new SearchField("taskBook", "任务本", taskBook.Name, 45));
            if (task.Due is { } due)
                fields.Add(new SearchField("due", "截止时间", SearchScoring.DateText(due), 25));
            var schedule = SearchScoring.ScheduleText(
                task.DtStart, task.PlannedEnd, task.EstimatedDuration, task.MinimumSegment);
            if (!string.IsNullOrWhiteSpace(schedule))
                fields.Add(new SearchField("schedule", "安排", schedule, 30));

            var taskId = task.Id.ToString("D");
            return new SearchIndexDocument(
                taskId,
                taskId,
                Domain,
                "calendar",
                "task",
                task.Title,
                $"/tasks?task={taskId}",
                fields.Select(field => new SearchIndexField(
                    field.Name, field.Label, field.Text, field.BaseScore, field.Index,
                    field.SourceId)).ToArray(),
                task.UpdatedAt,
                task.CreatedAt);
        }).ToArray();
    }
}
