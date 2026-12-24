namespace Jellyfin.Plugin.FieldLang.Tmdb;

/// <summary>How a TMDb lookup ended.</summary>
internal enum TmdbLookupStatus
{
    /// <summary>TMDb has no usable data for this request.</summary>
    NoData,

    /// <summary>TMDb returned data.</summary>
    Found,

    /// <summary>The request failed. A later run can succeed.</summary>
    Failed,

    /// <summary>No API key is configured, so nothing was requested.</summary>
    MissingApiKey,
}

/// <summary>The value of a lookup, and why there is none.</summary>
/// <typeparam name="T">The value type.</typeparam>
/// <param name="Status">How the lookup ended.</param>
/// <param name="Value">The value, or null.</param>
internal readonly record struct TmdbLookup<T>(TmdbLookupStatus Status, T? Value)
    where T : class
{
    /// <summary>Gets a value indicating whether missing data says nothing about TMDb's content.</summary>
    public bool IsInconclusive => Status is TmdbLookupStatus.Failed or TmdbLookupStatus.MissingApiKey;

    /// <summary>Continues with a part of the value.</summary>
    /// <typeparam name="TPart">The type of the part.</typeparam>
    /// <param name="select">Reads the part.</param>
    /// <returns>The lookup of the part.</returns>
    public TmdbLookup<TPart> Select<TPart>(Func<T, TPart?> select)
        where TPart : class
    {
        if (Value is null)
        {
            return new TmdbLookup<TPart>(Status, null);
        }

        var part = select(Value);
        return new TmdbLookup<TPart>(part is null ? TmdbLookupStatus.NoData : TmdbLookupStatus.Found, part);
    }
}

/// <summary>
/// TMDb rejects the API key or does not answer at all, so continuing a run would achieve nothing.
/// </summary>
public sealed class TmdbUnavailableException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="TmdbUnavailableException"/> class.</summary>
    /// <param name="message">A message for the administrator.</param>
    /// <param name="innerException">The last failure, if any.</param>
    public TmdbUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
