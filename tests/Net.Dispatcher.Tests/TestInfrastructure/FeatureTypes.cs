namespace Net.Dispatcher.Tests.TestInfrastructure;

public static class FeatureTypes
{
    /// <summary>Every type nested in <paramref name="features"/>, at any depth: what AddDispatcher would find in an assembly.</summary>
    public static IEnumerable<Type> NestedIn(Type features) =>
        features.GetNestedTypes().SelectMany(nested => NestedIn(nested).Prepend(nested));
}
