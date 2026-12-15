using System.Text.Json.Nodes;

namespace VovinamApi.Services;

public partial class LiveCourtStateStore
{
    public long SetEventSummary(string courtId, JsonNode summary)
    {
        var s = GetOrCreate(courtId);
        lock (s)
        {
            s.EventSummary = summary;
            return ++s.EventSummaryRevision;
        }
    }

    public JsonNode? GetEventSummary(string courtId)
    {
        var s = GetOrCreate(courtId);
        lock (s) return s.EventSummary;
    }

    public IEnumerable<(string CourtId, long Revision)> ClearSummariesForEvent(Guid eventId)
    {
        foreach (var (courtId, state) in _courts)
        {
            long revision;
            lock (state)
            {
                if (!Guid.TryParse(state.EventSummary?["eventId"]?.ToString(), out var id) || id != eventId) continue;
                state.EventSummary = null;
                revision = ++state.EventSummaryRevision;
            }
            yield return (courtId, revision);
        }
    }

    public long ClearEventSummary(string courtId)
    {
        var s = GetOrCreate(courtId);
        lock (s)
        {
            s.EventSummary = null;
            return ++s.EventSummaryRevision;
        }
    }
}
