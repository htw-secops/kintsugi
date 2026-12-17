using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

/// <summary>
/// Maps a <c>List&lt;T&gt;</c> property to a <c>jsonb</c> column holding a JSON array, defaulting to <c>[]</c> so existing rows
/// migrate to "none". Converted to JSON text rather than mapped as a jsonb POCO list so the in-memory provider the
/// repository tests use can hold it too (the same shape as <c>AuthenticationSettings.AdminAdditions</c>).
/// </summary>
internal static class JsonListColumn
{
    internal static PropertyBuilder<List<T>> HasJsonList<T>(this PropertyBuilder<List<T>> property) =>
        property
            .HasConversion(
                v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                v => JsonSerializer.Deserialize<List<T>>(v, (JsonSerializerOptions?)null) ?? new List<T>(),
                new ValueComparer<List<T>>(
                    (a, b) => a != null && b != null && JsonSerializer.Serialize(a, (JsonSerializerOptions?)null) == JsonSerializer.Serialize(b, (JsonSerializerOptions?)null),
                    v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null).GetHashCode(),
                    v => JsonSerializer.Deserialize<List<T>>(JsonSerializer.Serialize(v, (JsonSerializerOptions?)null), (JsonSerializerOptions?)null)!))
            .HasColumnType("jsonb")
            .HasDefaultValueSql("'[]'::jsonb")
            .IsRequired();
}
