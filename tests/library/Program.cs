using CsHighlights.Player;
var library = new Library(args[0], args[1]);
var movie = library.List().First();
Console.WriteLine($"{movie.Map} {movie.TotalFrames} frames, {movie.Rounds.Length} chapters");
if (movie.Rounds.Length == 0 || movie.TotalFrames == 0) throw new Exception("Missing chapters");
try { library.FileFor("../" + movie.Name); throw new Exception("Unsafe path"); } catch (ArgumentException) { }
foreach (var ch in movie.Rounds)
{
    string dest = await library.ExportAsync(movie.Name, ch.Round);
    Console.WriteLine($"R{ch.Round} exported, {ch.Frames} frames, {new FileInfo(dest).Length} bytes");
    if (dest != await library.ExportAsync(movie.Name, ch.Round)) throw new Exception("Reuse failed");
}
