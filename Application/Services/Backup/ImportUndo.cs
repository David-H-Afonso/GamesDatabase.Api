using System.Text.Json;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace GamesDatabase.Api.Application.Services.Backup;

/// <summary>Kept: added by the import but now used by something newer. Skipped: the owner deleted it afterwards.</summary>
internal sealed record UndoOutcome(int Kept, int Skipped);

/// <summary>
/// Takes back exactly what one import did, in the same account: what it overwrote or removed returns
/// to the copy made just before it, and what it added goes away. Every other row is left alone.
/// </summary>
internal static class ImportUndo
{
    private static bool IsLink(Type table) => table == typeof(PlaylistItem) || table == typeof(GamePlayWithMapping);

    /// <summary>The caller owns the transaction.</summary>
    public static async Task<UndoOutcome> ApplyAsync(GamesDbContext db, int userId, LibraryState copy, SafetyRecord record, CancellationToken token)
    {
        var added = record.Added.Select(change => new RowKey(change.Table, change.Key)).ToHashSet();
        var overwritten = record.Overwritten.Select(change => new RowKey(change.Table, change.Key)).ToHashSet();
        var removed = record.Removed.Select(change => new RowKey(change.Table, change.Key)).ToHashSet();
        var names = new List<(Type Table, object Item, string Name)>();
        var kept = 0;
        var skipped = 0;
        db.ChangeTracker.Clear();
        db.PreserveStoredValues = true;
        try
        {
            foreach (var table in AccountSnapshot.Tables.Where(IsLink))
            {
                var owned = await OwnedAsync(db, table, userId, token);
                db.RemoveRange(owned.Where(pair => added.Contains(pair.Key)).Select(pair => pair.Value));
                await db.SaveChangesAsync(token);
                db.ChangeTracker.Clear();
            }

            // Two views cannot hold one pinned slot, not even for a moment: free them before reverting.
            var pinned = await db.GameViews.Where(view => view.UserId == userId).ToListAsync(token);
            var unpin = pinned.Where(view => overwritten.Contains(new(nameof(GameView), JsonSerializer.Serialize(view.Id)))).ToList();
            var currentPins = unpin.ToDictionary(view => view.Id, view => view.PinnedSlot);
            foreach (var view in unpin) view.PinnedSlot = null;
            await db.SaveChangesAsync(token);
            db.ChangeTracker.Clear();

            foreach (var table in AccountSnapshot.Tables)
            {
                var entity = db.Model.FindEntityType(table)!;
                var columns = AccountSnapshot.Columns(entity).ToList();
                var owned = await OwnedAsync(db, table, userId, token);
                var inserted = new List<(object Item, Dictionary<IProperty, object?> Values)>();
                var uniqueName = entity.GetIndexes().Any(index => index.IsUnique && index.Properties.Select(p => p.Name).SequenceEqual(["UserId", "Name"]));
                foreach (var (key, stored) in copy.Rows.Where(row => row.Key.Table == table.Name))
                {
                    var exists = owned.TryGetValue(key, out var item);
                    if (!(overwritten.Contains(key) && exists) && !(removed.Contains(key) && !exists))
                    {
                        if (overwritten.Contains(key)) skipped++;
                        continue;
                    }
                    var values = columns.Where(property => stored.ContainsKey(property.Name))
                        .ToDictionary(property => property, property => stored[property.Name].Deserialize(property.ClrType));
                    var orphan = false;
                    foreach (var (property, value) in values.ToList())
                    {
                        var parent = property.GetContainingForeignKeys().FirstOrDefault()?.PrincipalEntityType;
                        if (value is not int id || parent is null || parent.ClrType == typeof(User)) continue;
                        if (await db.FindAsync(parent.ClrType, [id], token) is not null) continue;
                        if (property.IsNullable) values[property] = null;
                        else if (exists) values.Remove(property);
                        else orphan = true;
                    }
                    if (orphan) { skipped++; continue; }

                    if (!exists)
                    {
                        item = Activator.CreateInstance(table)!;
                        entity.FindProperty("UserId")?.PropertyInfo!.SetValue(item, userId);
                        var idProperty = entity.FindProperty("Id");
                        if (idProperty is not null)
                        {
                            var old = stored["Id"].Deserialize(idProperty.ClrType)!;
                            if (await db.FindAsync(table, [old], token) is null) idProperty.PropertyInfo!.SetValue(item, old);
                        }
                    }
                    var revision = item is CollectionPreferences preferences ? preferences.Revision : 0;
                    var nameColumn = values.Keys.FirstOrDefault(property => property.Name == "Name");
                    foreach (var (property, value) in values)
                        if (property.Name != "Id") property.PropertyInfo!.SetValue(item, value);
                    if (uniqueName && nameColumn is not null)
                    {
                        names.Add((table, item!, (string)values[nameColumn]!));
                        nameColumn.PropertyInfo!.SetValue(item, Guid.NewGuid().ToString("N"));
                    }
                    if (item is CollectionPreferences restored) restored.Revision = revision + 1;
                    if (item is Game game) game.ModifiedSinceExport = true;
                    if (item is GameView view)
                    {
                        var others = await db.GameViews.AsNoTracking().Where(other => other.UserId == userId && other.Id != view.Id && other.PinnedSlot != null).Select(other => other.PinnedSlot).ToListAsync(token);
                        if (view.PinnedSlot is not null && others.Contains(view.PinnedSlot)) view.PinnedSlot = null;
                        currentPins.Remove(view.Id);
                    }
                    if (!exists)
                    {
                        db.Add(item!);
                        inserted.Add((item!, values));
                    }
                    // Saved one view at a time so the next one sees which slots are taken.
                    if (item is GameView) await db.SaveChangesAsync(token);
                }
                await db.SaveChangesAsync(token);
                // A column with a database default ignores "false" or 0 on insert: write those again.
                foreach (var (item, values) in inserted)
                    foreach (var (property, value) in values)
                        if (property.Name is not ("Id" or "Name")) property.PropertyInfo!.SetValue(item, value);
                await db.SaveChangesAsync(token);
            }
            db.ChangeTracker.Clear();

            foreach (var table in AccountSnapshot.Tables.Reverse().Where(table => !IsLink(table) && table != typeof(User)))
            {
                var mine = added.Where(key => key.Table == table.Name).ToHashSet();
                if (mine.Count == 0) continue;
                var used = await ReferencedAsync(db, table, userId, token);
                foreach (var (key, item) in await OwnedAsync(db, table, userId, token))
                {
                    if (!mine.Contains(key)) continue;
                    if (used.Contains(key.Key)) kept++;
                    else db.Remove(item);
                }
                await db.SaveChangesAsync(token);
                db.ChangeTracker.Clear();
            }

            foreach (var group in names.GroupBy(entry => entry.Table))
            {
                var owned = (await AccountSnapshot.OwnedAsync(db, group.Key, userId, tracked: true, token)).ToList();
                var property = db.Model.FindEntityType(group.Key)!.FindProperty("Name")!.PropertyInfo!;
                var id = db.Model.FindEntityType(group.Key)!.FindProperty("Id")!.PropertyInfo!;
                var taken = owned.Select(item => (string)property.GetValue(item)!).ToHashSet(StringComparer.Ordinal);
                foreach (var (_, saved, name) in group)
                {
                    var item = owned.Single(row => id.GetValue(row)!.Equals(id.GetValue(saved)));
                    property.SetValue(item, taken.Add(name) ? name : AccountSnapshot.FreeName(name, taken));
                }
                await db.SaveChangesAsync(token);
                db.ChangeTracker.Clear();
            }
        }
        finally
        {
            db.PreserveStoredValues = false;
            db.ChangeTracker.Clear();
        }
        return new(kept, skipped);
    }

    private static async Task<Dictionary<RowKey, object>> OwnedAsync(GamesDbContext db, Type table, int userId, CancellationToken token)
    {
        var entity = db.Model.FindEntityType(table)!;
        var rows = new Dictionary<RowKey, object>();
        foreach (var item in await AccountSnapshot.OwnedAsync(db, table, userId, tracked: true, token))
            rows[new(table.Name, LibraryState.KeyOf(table.Name, name => JsonSerializer.Serialize(entity.FindProperty(name)!.PropertyInfo!.GetValue(item))))] = item;
        return rows;
    }

    /// <summary>IDs of this table that another stored row of the account still points at.</summary>
    private static async Task<HashSet<string>> ReferencedAsync(GamesDbContext db, Type table, int userId, CancellationToken token)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var dependent in AccountSnapshot.Tables)
        {
            var references = AccountSnapshot.Columns(db.Model.FindEntityType(dependent)!)
                .Where(property => property.GetContainingForeignKeys().FirstOrDefault()?.PrincipalEntityType.ClrType == table).ToList();
            if (references.Count == 0) continue;
            foreach (var item in await AccountSnapshot.OwnedAsync(db, dependent, userId, tracked: false, token))
                foreach (var property in references)
                    if (property.PropertyInfo!.GetValue(item) is { } value) used.Add(JsonSerializer.Serialize(value));
        }
        return used;
    }
}
