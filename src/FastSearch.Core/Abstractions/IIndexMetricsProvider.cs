using FastSearch.Core.Models;

namespace FastSearch.Core.Abstractions;

public interface IIndexMetricsProvider
{
    IndexMetricsSnapshot GetSnapshot();
}
