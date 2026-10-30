namespace DingoGameObjectsCMS.Mirror.Protocol
{
    /// <summary>Closed protocol values; successful command results intentionally include None.</summary>
    public static class RuntimeProtocolEnumValidation
    {
        public static bool IsDefined(RuntimeCommandRejectCode value) => value is
            RuntimeCommandRejectCode.None
            or RuntimeCommandRejectCode.SessionNotReady
            or RuntimeCommandRejectCode.InvalidSequence
            or RuntimeCommandRejectCode.UnknownCommand
            or RuntimeCommandRejectCode.InvalidStoreGeneration
            or RuntimeCommandRejectCode.PayloadTooLarge
            or RuntimeCommandRejectCode.RateLimited
            or RuntimeCommandRejectCode.MalformedPayload
            or RuntimeCommandRejectCode.ValidationFailed
            or RuntimeCommandRejectCode.HandlerFailed;

        public static bool IsDefined(RuntimeCoherentSampleRetirementReason value) => value is
            RuntimeCoherentSampleRetirementReason.OwnerRetired
            or RuntimeCoherentSampleRetirementReason.SessionChanged
            or RuntimeCoherentSampleRetirementReason.AuthorizationChanged
            or RuntimeCoherentSampleRetirementReason.ContentConflict
            or RuntimeCoherentSampleRetirementReason.WindowExceeded
            or RuntimeCoherentSampleRetirementReason.TransportUnavailable
            or RuntimeCoherentSampleRetirementReason.HandlerFailed
            or RuntimeCoherentSampleRetirementReason.RecoveryFailed;

        public static bool IsDefined(RuntimeTickInputBindingRetirementReason value) => value is
            RuntimeTickInputBindingRetirementReason.OwnerRetired
            or RuntimeTickInputBindingRetirementReason.ConnectionRemoved
            or RuntimeTickInputBindingRetirementReason.Conflict
            or RuntimeTickInputBindingRetirementReason.WindowExceeded
            or RuntimeTickInputBindingRetirementReason.RepairExpired
            or RuntimeTickInputBindingRetirementReason.HandlerFailed;
    }
}
