using System.Web.Script.Serialization;

namespace Linecast
{
    internal static class CoverAmbiguityTests
    {
        private static object Candidate(int seconds, string image)
        {
            return new {
                title = "Signal", artist = new { name = "Beacon" }, duration = seconds,
                album = new { title = "Orbit", cover_big = image }
            };
        }

        private static string Select(params object[] candidates)
        {
            var track = new Track { Title = "Signal", Artist = "Beacon", Album = "Orbit", Duration = 180000 };
            return CoverArt.Select(track, new JavaScriptSerializer().Serialize(new { data = candidates }));
        }

        public static void Run()
        {
            const string first = "https://cdn-images.dzcdn.net/images/cover/abc/500x500-000000-80-0-0.jpg";
            const string otherSize = "https://e-cdns-images.dzcdn.net/images/cover/abc/250x250-000000-80-0-0.jpg";
            const string second = "https://cdn-images.dzcdn.net/images/cover/def/500x500-000000-80-0-0.jpg";
            Tests.Check(Select(Candidate(180, first), Candidate(180, second), Candidate(180, first)) == null,
                "conflicting exact matches remain ambiguous after a duplicate");
            Tests.Check(Select(Candidate(178, first), Candidate(182, second)) == null,
                "equally distant results with different covers are ambiguous");
            Tests.Check(Select(Candidate(180, first), Candidate(180, otherSize)) == first,
                "multiple sizes and hosts for one cover do not create ambiguity");
            Tests.Check(Select(Candidate(179, first), Candidate(181, second), Candidate(180, second)) == second,
                "a closer unique match resolves an earlier tie");
        }
    }
}
