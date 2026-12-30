namespace CallCadence.UI.Services;

/// <summary>
/// A request rejected by the API with a message that is safe to show to the user.
/// </summary>
public sealed class ApiValidationException(string message) : Exception(message);
