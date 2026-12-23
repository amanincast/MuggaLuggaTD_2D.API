namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// How hard one fight in a core world is (the Riftborn's, the Underworld). The land's own, never bought with crystals, so its
    /// empower level doesn't stop where a rift's does (<see cref="RiftEmpowerRules.MaxLevel"/>).
    /// </summary>
    public readonly struct FightStrength
    {
        public FightStrength(int level, int empower, int modifiers, int signatures)
        {
            Level = level;
            Empower = empower;
            Modifiers = modifiers;
            Signatures = signatures;
        }

        /// <summary>The enemies' level.</summary>
        public int Level { get; }

        /// <summary>The empower level they stand at, the step's included.</summary>
        public int Empower { get; }

        /// <summary>How many rift modifiers the fight has.</summary>
        public int Modifiers { get; }

        /// <summary>How many signatures its lord takes turns with.</summary>
        public int Signatures { get; }

        public double HealthFactor => 1 + RiftEmpowerRules.HealthPerLevel * Empower;
        public double DamageFactor => 1 + RiftEmpowerRules.DamagePerLevel * Empower;
    }
}
