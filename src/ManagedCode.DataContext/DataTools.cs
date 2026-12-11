using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace ManagedCode.DataContext;

public static partial class DataTools
{
    /// <summary>Creates a tool that requires host approval by default.</summary>
    public static AIFunction Create(Delegate method, string name, string description, bool requireApproval = true)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        if (!ToolName().IsMatch(name))
        {
            throw new ArgumentException("A tool name must contain 1–64 ASCII letters, digits, underscores, or hyphens.", nameof(name));
        }

        var function = AIFunctionFactory.Create(method, new AIFunctionFactoryOptions { Name = name, Description = description });
        return requireApproval ? new ApprovalRequiredAIFunction(function) : function;
    }

    [GeneratedRegex(@"\A[a-zA-Z0-9_-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ToolName();
}
