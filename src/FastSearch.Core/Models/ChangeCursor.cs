namespace FastSearch.Core.Models;

public sealed record ChangeCursor(
    string Source,
    string Position,
    DateTimeOffset CapturedUtc);
