using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuPhysics.Constraints;
using BepuUtilities;
using BepuUtilities.Memory;

namespace Recubin;

internal partial class PhysicsEngine : Service, IDisposable {
    private const float StudsPerMeter = 20f;
    internal const float StepDuration = 1f / 60f;
    private readonly Workspace workspace;
    private readonly BufferPool pool = new();
    private readonly Simulation simulation;
    private readonly Dictionary<BaseCube, PhysicsBody> bodies = new();
    private readonly Dictionary<CollidableReference, BaseCube> collidables = new();
    private readonly List<VectorForce> vectorForces = new();
    private readonly List<CharacterMotor> characterMotors = new();
    private readonly Dictionary<Cube, Vector3> groundedBrakes = new();

    private sealed class PhysicsBody {
        public TypedIndex Shape;
        public BodyHandle Body;
        public StaticHandle Static;
        public bool Anchored;
        public Vector3 Size;
        public Cube.CubeType Type;
        public Vector3 Center;
        public Vector3 LastPosition;
        public Quaternion LastRotation;
        public Material Material;
        public float Mass;
    }

    public PhysicsEngine(Workspace workspace) {
        this.workspace = workspace;
        simulation = Simulation.Create(pool, new ContactCallbacks(this), new GravityCallbacks(workspace), new SolveDescription(8, 1));
        Instance.TreeChanged += OnTerrainTreeChanged;
    }

    private struct ContactCallbacks : INarrowPhaseCallbacks {
        private readonly PhysicsEngine engine;
        public ContactCallbacks(PhysicsEngine engine) { this.engine = engine; }
        public void Initialize(Simulation simulation) { }
        public bool AllowContactGeneration(int workerIndex, CollidableReference a, CollidableReference b, ref float speculativeMargin) {
            return (a.Mobility == CollidableMobility.Dynamic || b.Mobility == CollidableMobility.Dynamic)
                && engine.CanCollide(a) && engine.CanCollide(b);
        }
        public bool AllowContactGeneration(int workerIndex, CollidablePair pair, int childIndexA, int childIndexB) => true;
        public bool ConfigureContactManifold<TManifold>(int workerIndex, CollidablePair pair, ref TManifold manifold, out PairMaterialProperties material) where TManifold : unmanaged, IContactManifold<TManifold> {
            var a = engine.GetPhysicalProperties(pair.A);
            var b = engine.GetPhysicalProperties(pair.B);
            material = new PairMaterialProperties {
                FrictionCoefficient = (a.Friction + b.Friction) * 0.5f,
                MaximumRecoveryVelocity = MathF.Max(a.MaximumRecoveryVelocity, b.MaximumRecoveryVelocity),
                SpringSettings = a.SpringSettings
            };
            return true;
        }
        public bool ConfigureContactManifold(int workerIndex, CollidablePair pair, int childIndexA, int childIndexB, ref ConvexContactManifold manifold) => true;
        public void Dispose() { }
    }

    private struct GravityCallbacks : IPoseIntegratorCallbacks {
        private readonly Workspace workspace;
        private Vector3Wide gravityDt;
        public GravityCallbacks(Workspace workspace) { this.workspace = workspace; gravityDt = default; }
        public AngularIntegrationMode AngularIntegrationMode => AngularIntegrationMode.Nonconserving;
        public bool AllowSubstepsForUnconstrainedBodies => false;
        public bool IntegrateVelocityForKinematics => false;
        public void Initialize(Simulation simulation) { }
        public void PrepareForIntegration(float dt) { gravityDt = Vector3Wide.Broadcast(workspace.Gravity * (dt / StudsPerMeter)); }
        public void IntegrateVelocity(Vector<int> bodyIndices, Vector3Wide position, QuaternionWide orientation, BodyInertiaWide localInertia, Vector<int> integrationMask, int workerIndex, Vector<float> dt, ref BodyVelocityWide velocity) { velocity.Linear += gravityDt; }
    }

    private void Collect(Instance instance, HashSet<BaseCube> cubes) {
        if (instance is BaseCube cube) cubes.Add(cube);
        if (instance is VectorForce force && BelongsToWorkspace(force.Parent)) vectorForces.Add(force);
        if (instance is CharacterMotor motor && motor.Parent is Cube) characterMotors.Add(motor);
        if (terrainTreeDirty && instance is SmoothTerrain terrain && terrain.IsInWorkspace(workspace)) terrains.Add(terrain);
        foreach (var child in instance.Children.Values) Collect(child, cubes);
    }

    private void Add(BaseCube cube, Cube.CubeType type) {
        Vector3 center;
        BodyInertia inertia;
        TypedIndex shape;
        if (type == Cube.CubeType.Cylinder && cube.Size.X == cube.Size.Z) {
            center = Vector3.Zero;
            var cylinder = new Cylinder(cube.Size.X / (2 * StudsPerMeter), cube.Size.Y / StudsPerMeter);
            inertia = cylinder.ComputeInertia(cube.Mass);
            shape = simulation.Shapes.Add(cylinder);
        } else {
            Vector3[] points;
            if (type == Cube.CubeType.Cylinder) {
                const int segments = 12;
                points = new Vector3[segments * 2];
                for (int i = 0; i < segments; i++) {
                    float angle = 2 * MathF.PI * i / segments;
                    float x = MathF.Cos(angle) * cube.Size.X / (2 * StudsPerMeter);
                    float z = MathF.Sin(angle) * cube.Size.Z / (2 * StudsPerMeter);
                    float y = cube.Size.Y / (2 * StudsPerMeter);
                    points[2 * i] = new Vector3(x, -y, z);
                    points[2 * i + 1] = new Vector3(x, y, z);
                }
            } else {
                var mesh = Cube.GetMesh(type);
                points = mesh.Vertices.Select(vertex => vertex.Position * cube.Size / StudsPerMeter).ToArray();
            }
            var hull = new ConvexHull(points, pool, out center);
            inertia = hull.ComputeInertia(cube.Mass);
            shape = simulation.Shapes.Add(hull);
        }
        Quaternion rotation = cube.WorldCFrame.Rotation;
        var pose = new RigidPose(cube.WorldPosition / StudsPerMeter + Vector3.Transform(center, rotation), rotation);
        var entry = new PhysicsBody {
            Shape = shape, Anchored = cube.Anchored, Size = cube.Size, Type = type, Center = center,
            LastPosition = cube.WorldPosition, LastRotation = rotation, Material = cube.Material, Mass = cube.Mass
        };
        if (cube.Anchored) {
            entry.Static = simulation.Statics.Add(new StaticDescription(pose, shape));
            collidables.Add(new CollidableReference(entry.Static), cube);
        } else {
            entry.Body = simulation.Bodies.Add(BodyDescription.CreateDynamic(pose, inertia, new CollidableDescription(shape), new BodyActivityDescription(0.01f)));
            collidables.Add(new CollidableReference(CollidableMobility.Dynamic, entry.Body), cube);
        }
        bodies.Add(cube, entry);
    }

    private void Remove(BaseCube cube) {
        var entry = bodies[cube];
        if (entry.Anchored) {
            collidables.Remove(new CollidableReference(entry.Static));
            simulation.Statics.Remove(entry.Static);
        } else {
            collidables.Remove(new CollidableReference(CollidableMobility.Dynamic, entry.Body));
            simulation.Bodies.Remove(entry.Body);
        }
        simulation.Shapes.RemoveAndDispose(entry.Shape, pool);
        bodies.Remove(cube);
    }

    public void Update(float deltaTime) {
        if (!float.IsFinite(deltaTime) || deltaTime <= 0) throw new ArgumentOutOfRangeException(nameof(deltaTime));
        var cubes = new HashSet<BaseCube>();
        vectorForces.Clear();
        characterMotors.Clear();
        if (terrainTreeDirty) terrains.Clear();
        Collect(workspace, cubes);
        terrainTreeDirty = false;
        foreach (var cube in bodies.Keys.ToArray()) {
            if (!cubes.Contains(cube)) Remove(cube);
        }
        foreach (var cube in cubes) {
            var type = cube is Cube shaped ? shaped.Shape : Cube.CubeType.Block;
            if (bodies.TryGetValue(cube, out var entry) &&
                (entry.Size != cube.Size || entry.Type != type || entry.Anchored != cube.Anchored ||
                 (entry.Anchored && (entry.LastPosition != cube.WorldPosition || entry.LastRotation != cube.WorldCFrame.Rotation)))) {
                Remove(cube);
            }
            if (!bodies.TryGetValue(cube, out entry)) {
                Add(cube, type);
            } else {
                if (entry.Material != cube.Material || entry.Mass != cube.Mass) {
                    BodyVelocity velocity = default;
                    if (!entry.Anchored) velocity = simulation.Bodies[entry.Body].Velocity;
                    Remove(cube);
                    Add(cube, type);
                    entry = bodies[cube];
                    if (!entry.Anchored) simulation.Bodies[entry.Body].Velocity = velocity;
                } else if (!entry.Anchored && (entry.LastPosition != cube.WorldPosition || entry.LastRotation != cube.WorldCFrame.Rotation)) {
                    var body = simulation.Bodies[entry.Body];
                    body.Awake = true;
                    body.Pose = new RigidPose(cube.WorldPosition / StudsPerMeter + Vector3.Transform(entry.Center, cube.WorldCFrame.Rotation), cube.WorldCFrame.Rotation);
                }
            }
        }
        ApplyVectorForces(deltaTime);
        UpdateTerrain(deltaTime);
        foreach (var motor in characterMotors) ApplyCharacterMotor(motor, deltaTime);
        var heldPositions = new List<(BodyHandle Handle, Vector3 Position, Vector3 Up)>();
        foreach (var (cube, up) in groundedBrakes) {
            if (!bodies.TryGetValue(cube, out var entry) || entry.Anchored || !HasGroundSupport(cube, up)) continue;
            var body = simulation.Bodies[entry.Body];
            if (Vector3.Dot(body.Velocity.Linear, up) > 0.4f) continue;
            body.Velocity.Linear = up * Vector3.Dot(body.Velocity.Linear, up);
            heldPositions.Add((entry.Body, body.Pose.Position, up));
        }
        groundedBrakes.Clear();
        using (TerrainProfile.Measure("physics_simulation")) simulation.Timestep(deltaTime);
        foreach (var motor in characterMotors) KeepCharacterUpright(motor);
        foreach (var (handle, position, up) in heldPositions) {
            var body = simulation.Bodies[handle];
            Vector3 displacement = body.Pose.Position - position;
            body.Pose.Position = position + up * Vector3.Dot(displacement, up);
            body.Velocity.Linear = up * Vector3.Dot(body.Velocity.Linear, up);
        }
        var poses = new List<(BaseCube Cube, PhysicsBody Entry, CFrame Transform, int Depth)>();
        foreach (var (cube, entry) in bodies) {
            CFrame transform;
            if (entry.Anchored) {
                transform = new CFrame(entry.LastPosition, entry.LastRotation);
            } else {
                var pose = simulation.Bodies[entry.Body].Pose;
                var position = (pose.Position - Vector3.Transform(entry.Center, pose.Orientation)) * StudsPerMeter;
                transform = new CFrame(position, pose.Orientation);
            }
            int depth = 0;
            for (Instance? parent = cube.Parent; parent != null; parent = parent.Parent) depth++;
            poses.Add((cube, entry, transform, depth));
        }
        foreach (var item in poses.OrderBy(item => item.Depth)) {
            if (item.Entry.Anchored && FollowsDynamicPrimaryCube(item.Cube)) continue;
            if (!Model.TrySetPrimaryCubeWorldCFrame(item.Cube, item.Transform)) {
                item.Cube.WorldCFrame = item.Transform;
            }
        }

        foreach (var (cube, entry) in bodies) {
            if (entry.Anchored && FollowsDynamicPrimaryCube(cube)) continue;
            entry.LastPosition = cube.WorldPosition;
            entry.LastRotation = cube.WorldCFrame.Rotation;
        }
    }

    private static bool FollowsDynamicPrimaryCube(BaseCube cube) {
        for (Instance? parent = cube.Parent; parent != null; parent = parent.Parent) {
            if (parent is Model model && model.PrimaryCube is { Anchored: false } primary && primary != cube) return true;
        }
        return false;
    }

    private void ApplyVectorForces(float deltaTime) {
        foreach (var force in vectorForces) {
            if (force.Target is not { } cube || !bodies.TryGetValue(cube, out var entry) ||
                entry.Anchored || !BelongsToWorkspace(cube.Parent)) continue;

            var body = simulation.Bodies[entry.Body];
            var pose = body.Pose;
            Vector3 position = (pose.Position - Vector3.Transform(entry.Center, pose.Orientation)) * StudsPerMeter;
            Vector3 impulse = force.GetImpulse(position, deltaTime / StudsPerMeter);
            if (impulse == Vector3.Zero || !float.IsFinite(impulse.X) || !float.IsFinite(impulse.Y) || !float.IsFinite(impulse.Z)) continue;

            body.Awake = true;
            body.ApplyLinearImpulse(impulse);
        }
    }

    internal void JumpCharacter(Cube cube, Vector3 up) {
        groundedBrakes.Remove(cube);
        if (!bodies.TryGetValue(cube, out var entry) || entry.Anchored) return;
        var body = simulation.Bodies[entry.Body];
        if (Vector3.Dot(body.Velocity.Linear, up) > 0.08f || !HasGroundSupport(cube, up)) return;
        body.Awake = true;
        Vector3 impulse = up * (15f / StudsPerMeter * cube.Mass);
        body.ApplyLinearImpulse(impulse);
        TerrainProfile.Record("jump");
    }

    private void ApplyCharacterMotor(CharacterMotor motor, float deltaTime) {
        var requestedJump = motor.TakeJump();
        var up = motor.Up;
        float length = up.LengthSquared();
        if (motor.Parent is not Cube cube || !bodies.TryGetValue(cube, out var entry) || entry.Anchored ||
            !float.IsFinite(length) || length < 1e-8f) {
            motor.Grounded = false;
            motor.GroundCheckCountdown = 0;
            return;
        }
        up = Vector3.Normalize(up);
        var body = simulation.Bodies[entry.Body];
        KeepCharacterUpright(motor);
        float verticalSpeed = Vector3.Dot(body.Velocity.Linear, up);
        if (verticalSpeed > 0.08f) {
            motor.Grounded = false;
            motor.GroundCheckCountdown = 0;
            return;
        }
        if (requestedJump.HasValue || motor.GroundCheckCountdown-- <= 0 || verticalSpeed < -0.18f) {
            motor.Grounded = HasGroundSupport(cube, up);
            motor.GroundCheckCountdown = 3;
        }
        if (!motor.Grounded) return;
        if (requestedJump is { } jump && float.IsFinite(jump.LengthSquared()) && Vector3.Dot(jump, up) > 0) {
            groundedBrakes.Remove(cube);
            body.Awake = true;
            body.Velocity.Linear = jump / StudsPerMeter;
            motor.Grounded = false;
            motor.GroundCheckCountdown = 0;
            motor.JumpCount++;
            return;
        }
        var velocity = motor.DesiredVelocity;
        if (!float.IsFinite(velocity.LengthSquared()) || velocity == Vector3.Zero) {
            body.Velocity.Linear = up * verticalSpeed;
            groundedBrakes.Remove(cube);
            return;
        }
        SteerCharacter(cube, up, velocity, deltaTime);
    }

    private void KeepCharacterUpright(CharacterMotor motor) {
        Vector3 up = motor.Up;
        float length = up.LengthSquared();
        if (motor.Parent is not Cube cube || !bodies.TryGetValue(cube, out var entry) || entry.Anchored ||
            !float.IsFinite(length) || length < 1e-8f) return;
        up = Vector3.Normalize(up);
        var body = simulation.Bodies[entry.Body];
        var pose = body.Pose;
        Vector3 forward = Vector3.Transform(-Vector3.UnitZ, pose.Orientation);
        forward -= up * Vector3.Dot(forward, up);
        if (forward.LengthSquared() < 1e-6f) {
            Vector3 axis = MathF.Abs(up.Z) < 0.9f ? Vector3.UnitZ : Vector3.UnitX;
            forward = Vector3.Cross(up, axis);
        }
        Quaternion rotation = Quaternion.CreateFromRotationMatrix(
            Matrix4x4.CreateWorld(Vector3.Zero, Vector3.Normalize(forward), up));
        Vector3 origin = pose.Position - Vector3.Transform(entry.Center, pose.Orientation);
        body.Pose = new RigidPose(origin + Vector3.Transform(entry.Center, rotation), rotation);
        body.Velocity.Angular = Vector3.Zero;
        cube.WorldCFrame = new CFrame(origin * StudsPerMeter, rotation);
    }

    internal void BrakeCharacterOnGround(Cube cube, Vector3 up) {
        groundedBrakes.Remove(cube);
        if (!bodies.TryGetValue(cube, out var entry) || entry.Anchored) return;
        var body = simulation.Bodies[entry.Body];
        Vector3 velocity = body.Velocity.Linear;
        float vertical = Vector3.Dot(velocity, up);
        if (vertical > 0.4f) return;
        if (!HasGroundSupport(cube, up)) {
            body.Awake = true;
            return;
        }
        body.Velocity.Linear = up * vertical;
        groundedBrakes[cube] = up;
    }

    private bool HasGroundSupport(Cube cube, Vector3 up) {
        var options = new RaycastParams { Exclude = [cube.Parent ?? cube], IgnoreLiquids = true, IgnoreNonCollidable = true };
        Vector3 feet = cube.WorldPosition - up * (cube.Size.Y * 0.5f - 0.5f);
        if (Supported(feet)) return true;
        var rotation = cube.WorldCFrame.Rotation;
        for (int x = -1; x <= 1; x += 2)
            for (int z = -1; z <= 1; z += 2)
                if (Supported(feet + Vector3.Transform(new(x * cube.Size.X * 0.42f, 0, z * cube.Size.Z * 0.42f), rotation)))
                    return true;
        return false;

        bool Supported(Vector3 origin) => workspace.Raycast(origin, -up * 1.0f, options) is { } ground &&
            Vector3.Dot(ground.Normal, up) >= 0.5f;
    }

    internal void MoveCharacter(Cube cube, Vector3 direction, Vector3 up, float deltaTime) {
        SteerCharacter(cube, up, direction * 12f, deltaTime);
    }

    private void SteerCharacter(Cube cube, Vector3 up, Vector3 velocityStuds, float deltaTime) {
        groundedBrakes.Remove(cube);
        if (!bodies.TryGetValue(cube, out var entry) || entry.Anchored) return;
        var body = simulation.Bodies[entry.Body];
        Vector3 velocity = body.Velocity.Linear;
        Vector3 horizontal = velocity - up * Vector3.Dot(velocity, up);
        Vector3 desired = (velocityStuds - up * Vector3.Dot(velocityStuds, up)) / StudsPerMeter;
        Vector3 change = desired - horizontal;
        float maxChange = 80f / StudsPerMeter * deltaTime;
        if (change.LengthSquared() > maxChange * maxChange) change = Vector3.Normalize(change) * maxChange;
        if (change == Vector3.Zero) return;
        body.Awake = true;
        Vector3 impulse = change * cube.Mass;
        body.ApplyLinearImpulse(impulse);
    }

    internal void ConstrainAngularVelocity(Cube cube, Vector3 up) {
        if (bodies.TryGetValue(cube, out var entry) && !entry.Anchored) {
            var body = simulation.Bodies[entry.Body];
            var angular = body.Velocity.Angular;
            body.Velocity.Angular = up * Vector3.Dot(angular, up);
        }
    }

    private PhysicalProperties GetPhysicalProperties(CollidableReference reference) {
        if (collidables.TryGetValue(reference, out var cube)) return PhysicalProperties.For(cube.Material);
        if (terrainCollidables.TryGetValue(reference, out var material)) return PhysicalProperties.ForTerrainSurface(material);
        return PhysicalProperties.For(Material.Plastic);
    }

    public void Dispose() {
        Instance.TreeChanged -= OnTerrainTreeChanged;
        DisposeTerrainPrefetch();
        foreach (var terrain in terrainPhysics.Keys.ToArray()) RemoveTerrain(terrain);
        simulation.Dispose();
        foreach (var workerPool in terrainMeshWorkerPools) workerPool?.Clear();
        pool.Clear();
    }
}
