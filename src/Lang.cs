namespace SanthaiCoop
{
    /// <summary>
    /// The mod's own text in the game's language (the language button in the game's settings: Thai or English).
    /// Picked when the text is shown, so switching the language switches the mod's text too.
    /// </summary>
    internal static class Lang
    {
        internal static bool En => Santhai.Language == Santhai.GameLanguage.EN;

        internal static string T(string th, string en) => En ? en : th;

        /// <summary>An NPC's name the way the game shows it (a renamed pet has its own name in both languages).</summary>
        internal static string Npc(NPCCharacter n) => n == null ? "" : En && !string.IsNullOrEmpty(n.NameENG) ? n.NameENG : n.Name;

        /// <summary>
        /// A name given to an NPC (a pet's name from its owner's save): itself, unless it is only the NPC's own Thai or
        /// English name (never renamed), which follows our language.
        /// </summary>
        internal static string Npc(NPCCharacter n, string given)
        {
            if (n == null) return given ?? "";
            if (string.IsNullOrEmpty(given) || given == n.Name || given == n.NameENG) return Npc(n);
            return given;
        }
    }
}
