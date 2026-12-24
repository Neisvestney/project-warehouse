using System.ComponentModel.DataAnnotations;

namespace ProjectWarehouse.Server.Models;

public record DocumentStageActorDto(
    [property: Required] string Stage,
    [property: Required] Guid UserId,
    [property: Required] string UserName);
