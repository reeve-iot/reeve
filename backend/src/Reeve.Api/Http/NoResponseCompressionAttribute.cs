namespace Reeve.Api.Http;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true, AllowMultiple = false)]
public sealed class NoResponseCompressionAttribute : Attribute;
