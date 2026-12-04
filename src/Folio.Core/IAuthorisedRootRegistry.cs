using System.Collections.Generic;

namespace Folio.Core;

/// <summary>
/// Receives the active set of canonical authorised scan roots for enforcing host-side
/// handle broker containment (Task 5.4).
/// </summary>
public interface IAuthorisedRootRegistry
{
    void SetAuthorisedRoots(IEnumerable<string> canonicalRoots);
}
