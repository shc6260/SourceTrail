namespace Rel.App;

public class Broken
{
    // Intentionally unbound: 'unknown' is not declared. Syntax fallback may name candidates only.
    public void CallsUnknown() => unknown.UniqueTarget();
}
