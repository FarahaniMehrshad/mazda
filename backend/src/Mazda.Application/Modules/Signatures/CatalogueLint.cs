using Mazda.Domain.Modules.Signatures;

namespace Mazda.Application.Modules.Signatures;

/// <summary>The catalogue's static body rules, so an automatic fix is held to them too.</summary>
public interface ICatalogueLint
{
    IReadOnlyList<string> Issues(SignatureFunction function, string body);
}
