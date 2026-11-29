using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace GamesDatabase.Api.Contracts;

public sealed record PlaylistGroupDto(int Id, string Name, int SortOrder, string? Color = null);
public sealed class PlaylistGroupSaveDto
{
    [Required, MaxLength(150)]
    public string Name { get; set; } = string.Empty;
    private string? color;
    public string? Color
    {
        get => color;
        set { color = value; ColorSpecified = true; }
    }
    [JsonIgnore]
    public bool ColorSpecified { get; private set; }
}
public sealed record PlaylistDuplicateDto([Required, MaxLength(150)] string Name);
public sealed class PlaylistMoveDto
{
    public int? GroupId { get; set; }
    public List<int> OrderedIds { get; set; } = [];
}
