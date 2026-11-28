namespace Deterrence
{
    public static class SurgeryOutcome
    {
        // Exactly one outcome per attempted prisoner removal operation.
        public static string RuleFor(bool failed, bool harvested, bool removed)
            => failed ? "bump:failedSurgery" : !removed ? null
                : harvested ? "bump:organ" : "bump:amputation";

        // A prosthetic installed over a healthy part removes it, so it counts like a removal. Failures count nothing.
        public static string InstallRuleFor(bool failed, bool harvested)
            => failed ? null : harvested ? "bump:organ" : "bump:amputation";
    }
}
