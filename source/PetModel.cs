using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace ChatGPTQuota
{
    // Loads the embedded Vuena glTF and skins its small desktop mesh in WPF.
    sealed class PetModel
    {
        static readonly Lazy<PetModel> Shared = new Lazy<PetModel>(() => new PetModel());
        readonly Material material;
        readonly Int32Collection triangles;
        readonly PointCollection textureCoordinates;
        readonly Point3D[] positions;
        readonly Vector3D[] normals;
        readonly byte[] jointIndices;
        readonly float[] weights;
        readonly Bone[] bones;
        readonly Dictionary<string, Clip> clips = new Dictionary<string, Clip>();

        sealed class Bone
        {
            public string Name;
            public int Parent;
            public Matrix3D InverseBind;
            public Vector3D Translation, Scale;
            public Quaternion Rotation;
        }

        sealed class Clip
        {
            public readonly List<Track> Tracks = new List<Track>();
            public float Duration;
        }

        sealed class Track
        {
            public int Bone, Width;
            public string Path;
            public bool Step;
            public float[] Times, Values;

            public void Sample(float time, out int from, out int to, out double blend)
            {
                int index = Array.BinarySearch(Times, time);
                if (index >= 0)
                {
                    from = to = index * Width;
                    blend = 0;
                    return;
                }
                int next = Math.Min(Times.Length - 1, ~index);
                int previous = Math.Max(0, next - 1);
                from = previous * Width;
                to = next * Width;
                blend = Step || previous == next ? 0 :
                    Math.Max(0, Math.Min(1, (time - Times[previous]) / (Times[next] - Times[previous])));
            }
        }

        // The names in these classes match the fields of glTF 2.0.
#pragma warning disable 0649
        sealed class Document
        {
            public Accessor[] accessors;
            public View[] bufferViews;
            public Node[] nodes;
            public Skin[] skins;
            public Mesh[] meshes;
            public GltfImage[] images;
            public GltfAnimation[] animations;
        }
        sealed class Accessor { public int bufferView, byteOffset, count; }
        sealed class View { public int byteOffset, byteLength; }
        sealed class Node { public string name; public int[] children; public float[] translation, rotation, scale; }
        sealed class Skin { public int inverseBindMatrices; public int[] joints; }
        sealed class Mesh { public Primitive[] primitives; }
        sealed class Primitive { public Dictionary<string, int> attributes; public int indices; }
        sealed class GltfImage { public string name; public int bufferView; }
        sealed class GltfAnimation { public string name; public Channel[] channels; public Sampler[] samplers; }
        sealed class Channel { public int sampler; public Target target; }
        sealed class Target { public int node; public string path; }
        sealed class Sampler { public int input, output; public string interpolation; }
#pragma warning restore 0649

        sealed class Glb
        {
            readonly byte[] bytes;
            readonly int binaryOffset;
            public readonly Document Data;

            public Glb()
            {
                using (var source = Assembly.GetExecutingAssembly().GetManifestResourceStream("ChatGPTQuota.OrangeCat.glb"))
                using (var copy = new MemoryStream())
                {
                    if (source == null) throw new InvalidDataException("The orange cat resource is missing.");
                    source.CopyTo(copy);
                    bytes = copy.ToArray();
                }
                if (BitConverter.ToUInt32(bytes, 0) != 0x46546C67 || BitConverter.ToInt32(bytes, 4) != 2)
                    throw new InvalidDataException("Invalid cat model header.");
                int length = BitConverter.ToInt32(bytes, 12);
                binaryOffset = 28 + length;
                Data = new JavaScriptSerializer().Deserialize<Document>(Encoding.UTF8.GetString(bytes, 20, length));
            }

            int Offset(Accessor accessor) { return binaryOffset + Data.bufferViews[accessor.bufferView].byteOffset + accessor.byteOffset; }

            public float[] ReadFloat(int id, int width)
            {
                var accessor = Data.accessors[id];
                var result = new float[accessor.count * width];
                Buffer.BlockCopy(bytes, Offset(accessor), result, 0, result.Length * sizeof(float));
                return result;
            }

            public byte[] ReadJoints(int id)
            {
                var accessor = Data.accessors[id];
                var result = new byte[accessor.count * 4];
                Buffer.BlockCopy(bytes, Offset(accessor), result, 0, result.Length);
                return result;
            }

            public Int32Collection ReadTriangles(int id)
            {
                var accessor = Data.accessors[id];
                int offset = Offset(accessor);
                var result = new Int32Collection(accessor.count);
                for (int i = 0; i < accessor.count; i++) result.Add(BitConverter.ToUInt16(bytes, offset + i * sizeof(ushort)));
                result.Freeze();
                return result;
            }

            public Material ReadMaterial()
            {
                var view = Data.bufferViews[Data.images.Single(i => i.name == "animal_cat_albedo").bufferView];
                var texture = new BitmapImage();
                using (var stream = new MemoryStream(bytes, binaryOffset + view.byteOffset, view.byteLength, false))
                {
                    texture.BeginInit();
                    texture.StreamSource = stream;
                    texture.DecodePixelWidth = 512;
                    texture.CacheOption = BitmapCacheOption.OnLoad;
                    texture.EndInit();
                    texture.Freeze();
                }
                var result = new DiffuseMaterial(new ImageBrush(texture));
                result.Freeze();
                return result;
            }
        }

        PetModel()
        {
            var glb = new Glb();
            var document = glb.Data;
            var low = document.meshes[1].primitives[0];
            var attributes = low.attributes;
            var vertices = glb.ReadFloat(attributes["POSITION"], 3);
            var directions = glb.ReadFloat(attributes["NORMAL"], 3);
            var uv = glb.ReadFloat(attributes["TEXCOORD_0"], 2);
            positions = new Point3D[vertices.Length / 3];
            normals = new Vector3D[positions.Length];
            textureCoordinates = new PointCollection(positions.Length);
            for (int i = 0; i < positions.Length; i++)
            {
                var vertex = Vector(vertices, i * 3);
                positions[i] = new Point3D(vertex.X, vertex.Y, vertex.Z);
                normals[i] = Vector(directions, i * 3);
                textureCoordinates.Add(new Point(uv[i * 2], uv[i * 2 + 1]));
            }
            textureCoordinates.Freeze();
            weights = glb.ReadFloat(attributes["WEIGHTS_0"], 4);
            jointIndices = glb.ReadJoints(attributes["JOINTS_0"]);
            triangles = glb.ReadTriangles(low.indices);
            material = glb.ReadMaterial();

            var skin = document.skins[0];
            var indexByNode = skin.joints.Select((node, index) => new { node, index }).ToDictionary(x => x.node, x => x.index);
            var parents = new Dictionary<int, int>();
            foreach (int parent in skin.joints)
                foreach (int child in document.nodes[parent].children ?? new int[0])
                    parents[child] = indexByNode[parent];
            var inverse = glb.ReadFloat(skin.inverseBindMatrices, 16);
            bones = new Bone[skin.joints.Length];
            for (int i = 0; i < bones.Length; i++)
            {
                int nodeId = skin.joints[i], parent;
                var node = document.nodes[nodeId];
                int m = i * 16;
                bones[i] = new Bone { Name = node.name, Parent = parents.TryGetValue(nodeId, out parent) ? parent : -1,
                    InverseBind = new Matrix3D(inverse[m], inverse[m + 1], inverse[m + 2], inverse[m + 3],
                        inverse[m + 4], inverse[m + 5], inverse[m + 6], inverse[m + 7], inverse[m + 8], inverse[m + 9],
                        inverse[m + 10], inverse[m + 11], inverse[m + 12], inverse[m + 13], inverse[m + 14], inverse[m + 15]),
                    Translation = node.translation == null ? new Vector3D() : Vector(node.translation, 0),
                    Rotation = node.rotation == null ? Quaternion.Identity : Rotation(node.rotation, 0),
                    Scale = node.scale == null ? new Vector3D(1, 1, 1) : Vector(node.scale, 0) };
            }
            foreach (var animation in document.animations.Where(a =>
                a.name == "idle" || a.name == "walk" || a.name == "sit" || a.name == "sleep"))
            {
                var clip = new Clip();
                foreach (var channel in animation.channels.Where(c => indexByNode.ContainsKey(c.target.node)))
                {
                    var sampler = animation.samplers[channel.sampler];
                    int width = channel.target.path == "rotation" ? 4 : 3;
                    var times = glb.ReadFloat(sampler.input, 1);
                    clip.Tracks.Add(new Track { Bone = indexByNode[channel.target.node], Width = width, Path = channel.target.path,
                        Step = sampler.interpolation == "STEP", Times = times, Values = glb.ReadFloat(sampler.output, width) });
                    clip.Duration = Math.Max(clip.Duration, times[times.Length - 1]);
                }
                clips.Add(animation.name, clip);
            }
        }

        static Vector3D Vector(float[] values, int start) { return new Vector3D(values[start], values[start + 1], values[start + 2]); }
        static Quaternion Rotation(float[] values, int start)
        { return new Quaternion(values[start], values[start + 1], values[start + 2], values[start + 3]); }

        public static GeometryModel3D Create(FrameworkElement host, PetPose pose, bool animated)
        {
            var model = Shared.Value;
            var player = new Player(model, pose);
            player.Draw(0, animated);
            if (animated)
            {
                var elapsed = new Stopwatch();
                var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(32) };
                timer.Tick += delegate {
                    if (!player.Draw(elapsed.Elapsed.TotalSeconds, true)) timer.Stop();
                };
                host.Loaded += delegate { elapsed.Restart(); timer.Start(); };
                host.Unloaded += delegate { timer.Stop(); };
            }
            return player.Geometry;
        }

        sealed class Player
        {
            readonly PetModel model;
            readonly MeshGeometry3D mesh;
            readonly PetPose pose;
            readonly Clip clip;
            readonly Vector3D[] translations, scales;
            readonly Quaternion[] rotations;
            readonly Matrix3D[] worlds, transforms;
            public readonly GeometryModel3D Geometry;

            public Player(PetModel model, PetPose pose)
            {
                this.model = model;
                this.pose = pose;
                clip = model.clips[pose == PetPose.Sleeping ? "sleep" : pose == PetPose.Walking ? "walk" :
                    pose == PetPose.Waiting ? "sit" : "idle"];
                int count = model.bones.Length;
                translations = new Vector3D[count];
                scales = new Vector3D[count];
                rotations = new Quaternion[count];
                worlds = new Matrix3D[count];
                transforms = new Matrix3D[count];
                mesh = new MeshGeometry3D { TextureCoordinates = model.textureCoordinates, TriangleIndices = model.triangles };
                Geometry = new GeometryModel3D(mesh, model.material) { BackMaterial = model.material };
            }

            public bool Draw(double seconds, bool animated)
            {
                var bones = model.bones;
                for (int i = 0; i < bones.Length; i++)
                {
                    translations[i] = bones[i].Translation;
                    scales[i] = bones[i].Scale;
                    rotations[i] = bones[i].Rotation;
                }
                float time = pose == PetPose.Waiting ? Math.Min((float)seconds, clip.Duration) :
                    (float)(seconds % clip.Duration);
                if (!animated) time = pose == PetPose.Sleeping || pose == PetPose.Waiting ? clip.Duration * .70f : 0;
                foreach (var track in clip.Tracks)
                {
                    int from, to;
                    double blend;
                    track.Sample(time, out from, out to, out blend);
                    int index = track.Bone;
                    if (track.Path == "rotation")
                    {
                        var first = Rotation(track.Values, from);
                        rotations[index] = blend == 0 ? first : Quaternion.Slerp(first, Rotation(track.Values, to), blend);
                    }
                    else
                    {
                        var first = Vector(track.Values, from);
                        var value = blend == 0 ? first : first + (Vector(track.Values, to) - first) * blend;
                        if (track.Path == "scale") scales[index] = value;
                        else translations[index] = value;
                    }
                }
                for (int i = 0; i < bones.Length; i++)
                {
                    var bone = bones[i];
                    var parent = bone.Parent < 0 ? Matrix3D.Identity : worlds[bone.Parent];
                    var matrix = Matrix3D.Identity;
                    matrix.Scale(scales[i]);
                    matrix.Rotate(rotations[i]);
                    if (pose == PetPose.Dancing && animated)
                        PetScene.MoveDanceBone(bone.Name, seconds, parent, ref matrix);
                    matrix.Translate(translations[i]);
                    worlds[i] = matrix * parent;
                    transforms[i] = bone.InverseBind * worlds[i];
                }
                var points = new Point3DCollection(model.positions.Length);
                var directions = new Vector3DCollection(model.normals.Length);
                for (int i = 0; i < model.positions.Length; i++)
                {
                    var position = new Vector3D();
                    var normal = new Vector3D();
                    for (int influence = i * 4; influence < i * 4 + 4; influence++)
                    {
                        float weight = model.weights[influence];
                        if (weight <= 0) continue;
                        var transform = transforms[model.jointIndices[influence]];
                        position += (Vector3D)transform.Transform(model.positions[i]) * weight;
                        normal += transform.Transform(model.normals[i]) * weight;
                    }
                    normal.Normalize();
                    points.Add((Point3D)position);
                    directions.Add(normal);
                }
                points.Freeze();
                directions.Freeze();
                mesh.Positions = points;
                mesh.Normals = directions;
                return pose != PetPose.Waiting || seconds < clip.Duration;
            }
        }
    }
}
