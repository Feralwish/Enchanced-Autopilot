namespace EnhancedAutopilot.Prototype;

// Availability observed on the current vessel. Power recovery may require
// the startup demand even though normal navigation is not yet possible.
internal enum PropulsionState { Unavailable, NoPower, Calibrating, Ready }
