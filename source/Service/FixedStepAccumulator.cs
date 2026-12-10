namespace Recubin;

internal sealed class FixedStepAccumulator {
    internal const int MaximumStepsPerFrame = 8;
    private double remainder;

    internal double Remainder => remainder;

    internal int Accumulate(double elapsedSeconds, double timeScale) {
        if (!double.IsFinite(elapsedSeconds) || elapsedSeconds < 0) throw new ArgumentOutOfRangeException(nameof(elapsedSeconds));
        if (!double.IsFinite(timeScale) || timeScale <= 0) throw new ArgumentOutOfRangeException(nameof(timeScale));

        double total = remainder + elapsedSeconds * timeScale;
        if (!double.IsFinite(total)) {
            remainder = 0;
            return MaximumStepsPerFrame;
        }

        double wholeSteps = Math.Floor(total / PhysicsEngine.StepDuration);
        remainder = total - wholeSteps * PhysicsEngine.StepDuration;
        return (int)Math.Min(wholeSteps, MaximumStepsPerFrame);
    }
}
