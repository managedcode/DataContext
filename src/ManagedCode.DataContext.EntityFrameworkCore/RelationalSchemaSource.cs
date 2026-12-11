namespace ManagedCode.DataContext.EntityFrameworkCore;

/// <summary>Specifies where DataContext obtains the metadata for an exposed table or view.</summary>
public enum RelationalSchemaSource
{
    EntityFrameworkModel,
    Database
}
