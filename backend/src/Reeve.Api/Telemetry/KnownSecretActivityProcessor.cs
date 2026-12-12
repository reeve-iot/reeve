using System.Diagnostics;
using System.Collections;
using OpenTelemetry;
using Reeve.Application.Abstractions;

namespace Reeve.Api.Telemetry;

public sealed class KnownSecretActivityProcessor(IKnownSecretRegistry knownSecrets) : BaseProcessor<Activity>
{
    public override void OnEnd(Activity activity)
    {
        var spanTags = activity.TagObjects.ToArray();
        var immutableDuplicateMatch = spanTags.GroupBy(tag => tag.Key, StringComparer.Ordinal)
            .Any(group => group.Count() > 1 && group.Any(tag => ContainsMatch(tag.Value)));
        foreach (var tag in spanTags)
        {
            if (ContainsMatch(tag.Value))
                activity.SetTag(tag.Key, MaskValue(tag.Value));
        }
        if (!string.IsNullOrEmpty(activity.StatusDescription))
            activity.SetStatus(activity.Status, knownSecrets.Mask(activity.StatusDescription));
        var unsafeEvent = immutableDuplicateMatch || activity.Events.Any(activityEvent => HasMatch(activityEvent.Tags))
            || activity.Links.Any(link => HasMatch(link.Tags));
        foreach (var activityEvent in activity.Events)
            MaskTags(activityEvent.Tags);
        foreach (var link in activity.Links)
            MaskTags(link.Tags);
        if (unsafeEvent)
            activity.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
    }

    private bool HasMatch(IEnumerable<KeyValuePair<string, object?>>? tags) => tags is not null
        && tags is not ActivityTagsCollection
        && tags is not ICollection<KeyValuePair<string, object?>> { IsReadOnly: false }
        && tags.Any(tag => ContainsMatch(tag.Value));

    private void MaskTags(IEnumerable<KeyValuePair<string, object?>>? tags)
    {
        if (tags is null)
            return;
        var values = tags.ToArray();
        if (tags is ActivityTagsCollection mutableTags)
        {
            MaskMutableTags(mutableTags, values);
            return;
        }
        if (tags is ICollection<KeyValuePair<string, object?>> collection && !collection.IsReadOnly)
            MaskCollectionTags(collection, values);
    }

    private void MaskMutableTags(ActivityTagsCollection mutableTags, KeyValuePair<string, object?>[] values)
    {
        foreach (var tag in values)
        {
            if (ContainsMatch(tag.Value))
            {
                mutableTags[tag.Key] = MaskValue(tag.Value);
            }
        }
    }

    private void MaskCollectionTags(ICollection<KeyValuePair<string, object?>> collection, KeyValuePair<string, object?>[] values)
    {
        foreach (var tag in values)
            if (tag.Value is not null)
            {
                var text = tag.Value.ToString() ?? "";
                var masked = knownSecrets.Mask(text);
                if (masked != text)
                {
                    collection.Remove(tag);
                    collection.Add(new KeyValuePair<string, object?>(tag.Key, masked));
                }
            }
    }

    private bool ContainsMatch(object? value)
    {
        if (value is null)
            return false;
        if (value is string text)
            return knownSecrets.Mask(text) != text;
        if (value is IEnumerable values)
        {
            foreach (var item in values)
                if (ContainsMatch(item))
                    return true;
            return false;
        }
        var rendered = value.ToString();
        return rendered is not null && knownSecrets.Mask(rendered) != rendered;
    }

    private object? MaskValue(object? value)
    {
        if (value is null || !ContainsMatch(value))
            return value;
        if (value is string text)
            return knownSecrets.Mask(text);
        if (value is IEnumerable<string?> strings)
            return strings.Select(text => text is null ? null : knownSecrets.Mask(text)).ToArray();
        if (value is IEnumerable values)
        {
            var sanitized = new List<object?>();
            foreach (var item in values)
                sanitized.Add(MaskValue(item));
            return sanitized.ToArray();
        }
        var rendered = value.ToString();
        return rendered is null ? value : knownSecrets.Mask(rendered);
    }
}
