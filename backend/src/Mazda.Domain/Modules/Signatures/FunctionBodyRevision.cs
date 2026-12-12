using Mazda.Domain.Common;

namespace Mazda.Domain.Modules.Signatures;

/// <summary>
/// A function body as it was before an automatic fix replaced it: what "undo"
/// restores. <see cref="SessionId"/> is the operation that made the fix (a
/// validation run); it is not a foreign key.
/// </summary>
public class FunctionBodyRevision : Entity
{
    public Guid FunctionId { get; private set; }
    public Guid SignatureId { get; private set; }
    public Guid? SessionId { get; private set; }
    public string Body { get; private set; } = string.Empty;
    public string Reason { get; private set; } = string.Empty;

    private FunctionBodyRevision() { }

    public FunctionBodyRevision(Guid functionId, Guid signatureId, Guid? sessionId, string body, string reason)
    {
        FunctionId = functionId; SignatureId = signatureId; SessionId = sessionId; Body = body; Reason = reason;
    }
}
