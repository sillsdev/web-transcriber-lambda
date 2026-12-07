namespace SIL.Transcriber.Utility
{
    //where a recording is published to (a mediafile's or section's PublishTo)
    public static class PublishDestinations
    {
        //public: what titles, book names and movements are always published as
        public const string Public = "{\"Public\": \"true\"}";
        public const string None = "{}";

        //the keys a PublishTo may have
        public static class Keys
        {
            public const string Public = "Public";
            public const string Beta = "Beta";
            public const string OBTHelps = "OBTHelps";
            public const string Internalization = "Internalization";
            //a section's: what it's published to applies to its passages too (taken out once done)
            public const string Propagate = "Propagate";
            //set false on a section's recordings when its passages are unpublished
            public const string PublishPassage = "PublishPassage";
        }

        //published to Akuo (public, beta or OBT Helps). Looks for the key anywhere in the text, as it always has.
        public static bool ToAkuo(string? publishTo) =>
            publishTo != null
            && (publishTo.Contains(Keys.Public) || publishTo.Contains(Keys.Beta) || publishTo.Contains(Keys.OBTHelps));

        //published as a shared resource
        public static bool AsSharedResource(string? publishTo) =>
            publishTo != null && publishTo.Contains(Keys.Internalization);
    }
}
