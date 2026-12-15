using SIL.Harmony.Entities;

namespace SIL.Harmony.Changes;

internal interface IDeleteChange;

public class DeleteChange<T>(Guid entityId) : EditChange<T>(entityId), IPolyType, IDeleteChange
    where T : class
{
    public static string TypeName => "delete:" + typeof(T).Name;

    public override ValueTask ApplyChange(T entity, IChangeContext context)
    {
        context.Adapt(entity).DeletedAt = context.Commit.DateTime;
        return ValueTask.CompletedTask;
    }
}
