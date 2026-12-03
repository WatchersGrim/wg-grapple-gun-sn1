using System;
using System.Collections;
using System.Collections.Generic;
using BepInEx;
using HarmonyLib;
using Nautilus.Assets;
using Nautilus.Assets.Gadgets;
using Nautilus.Crafting;
using Nautilus.Utility;
using UnityEngine;

namespace WGGrappleGun
{
    [BepInPlugin(PluginGuid, "WG Grapple Gun", "1.8.5")]
    public class GrappleGunPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "wg.client.grapplegun";

        public static GrappleGunPlugin Instance { get; private set; }

        private CustomPrefab grappleGunPrefab;
        internal static TechType GrappleTechType => Instance?.grappleGunPrefab?.Info.TechType ?? TechType.None;
        private static AssetBundle modelBundle;
        private static GameObject modelPrefab;

        private void Awake()
        {
            try
            {
                Load();
            }
            catch (Exception e)
            {
                Logger.LogFatal("WG Grapple Gun failed to load: " + e);
            }
        }

        private void Load()
        {
            Instance = this;

            var info = PrefabInfo.WithTechType("wg_grapplegun", "Grapple Gun",
                "An untested Grapple Gun using Stasis Technology to pull personel in a particular direction");
            var icon = LoadIcon();
            if (icon != null) info = info.WithIcon(icon);

            grappleGunPrefab = new CustomPrefab(info);
            grappleGunPrefab.SetGameObject((IOut<GameObject> result) => BuildGrappleGun(result, info.TechType));

            grappleGunPrefab.AddGadget(new EquipmentGadget(grappleGunPrefab, EquipmentType.Hand));
            grappleGunPrefab.AddGadget(new ScanningGadget(grappleGunPrefab) { RequiredForUnlock = TechType.None }
                .WithCompoundTechsForUnlock(new List<TechType> { TechType.ExosuitGrapplingArmModule }));

            var recipe = new RecipeData(
                new Ingredient(TechType.ExosuitGrapplingArmModule, 1),
                new Ingredient(TechType.Battery, 1),
                new Ingredient(TechType.Magnetite, 2)
            );
            grappleGunPrefab.AddGadget(new CraftingGadget(grappleGunPrefab, recipe)
                .WithFabricatorType(CraftTree.Type.Fabricator)
                .WithStepsToFabricatorTab("Personal", "Tools")
                .WithCraftingTime(5f));

            grappleGunPrefab.Register();
            Nautilus.Handlers.CraftDataHandler.AddToGroup(TechGroup.Personal, TechCategory.Tools, info.TechType);
            new Harmony(PluginGuid).PatchAll();
            Logger.LogInfo("Grapple Gun registered.");
        }

        private static Sprite LoadIcon()
        {
            using var stream = typeof(GrappleGunPlugin).Assembly.GetManifestResourceStream("WGGrappleGun.GrappleGunIcon.png");
            if (stream == null) return null;
            using var buffer = new System.IO.MemoryStream();
            stream.CopyTo(buffer);
            var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (ImageConversion.LoadImage(texture, buffer.ToArray(), true))
                return Sprite.Create(texture, new Rect(0, 0, texture.width, texture.height), new Vector2(0.5f, 0.5f));

            UnityEngine.Object.Destroy(texture);
            return null;
        }

        private static IEnumerator BuildGrappleGun(IOut<GameObject> result, TechType techType)
        {
            var rifleRequest = CraftData.GetPrefabForTechTypeAsync(TechType.StasisRifle);
            yield return rifleRequest;
            var riflePrefab = rifleRequest.GetResult();
            var rifle = riflePrefab != null ? riflePrefab.GetComponent<StasisRifle>() : null;
            var exosuitRequest = CraftData.GetPrefabForTechTypeAsync(TechType.Exosuit);
            yield return exosuitRequest;
            var exosuitPrefab = exosuitRequest.GetResult();
            var exosuit = exosuitPrefab != null ? exosuitPrefab.GetComponent<Exosuit>() : null;

            var root = new GameObject("GrappleGun");
            root.SetActive(false);

            var heldModel = new GameObject("HeldModel").transform;
            heldModel.SetParent(root.transform, false);
            var fabricationModel = new GameObject("FabricationModel").transform;
            fabricationModel.SetParent(heldModel, false);

            Transform mesh = null;
            bool loaded = false;
            try
            {
                loaded = TryLoadModel(fabricationModel, out mesh);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[GrappleGun] bundle load failed, using primitive model: " + e.Message);
            }
            if (!loaded)
                BuildFallbackModel(fabricationModel, out mesh);

            const float scale = 0.56f;
            const float gripScale = scale / 0.52f;
            Vector3 grip = loaded ? new Vector3(-0.265f, 0.1025f, 0f) : new Vector3(-0.4f, 0.05f, 0f);
            Quaternion meshRotation = Quaternion.Euler(0f, -90f, 0f);
            mesh.localRotation = meshRotation;
            mesh.localScale = Vector3.one * scale;
            mesh.localPosition = -(meshRotation * (grip * scale)) + Vector3.down * 0.004f;

            bool textured = ApplyGameShader(root);
            TintModel(root, textured ? Color.white : new Color(0.84f, 0.85f, 0.87f));
            ConfigureFabricatorPreview(fabricationModel);

            var muzzle = new GameObject("Front").transform;
            muzzle.SetParent(heldModel, false);
            muzzle.localPosition = heldModel.InverseTransformPoint(
                mesh.TransformPoint(new Vector3(0.5f, loaded ? 0.18f : 0.15f, 0f)));

            var gun = root.AddComponent<GrappleGun>();
            gun.launchSound = FindLaunchSound(exosuit);
            SetStasisEffects(gun, rifle);
            gun.front = muzzle;
            gun.heldModel = heldModel;
            gun.socket = PlayerTool.Socket.Camera;

            gun.rightHandIKTarget = CreateHandTarget(heldModel, "RearGrip",
                new Vector3(0.018f, 0.0265f, 0f) * gripScale);
            gun.leftHandIKTarget = CreateHandTarget(heldModel, "Foregrip",
                new Vector3(0.031f, -0.0075f, 0.235f) * gripScale);

            var mainCol = root.AddComponent<BoxCollider>();
            mainCol.center = new Vector3(0f, 0f, 0.14f) * gripScale;
            mainCol.size = new Vector3(0.14f, 0.17f, 0.52f) * gripScale;
            gun.mainCollider = mainCol;
            var body = root.AddComponent<Rigidbody>();
            body.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;

            PrefabUtils.AddBasicComponents(root, "wg_grapplegun", techType, LargeWorldEntity.CellLevel.Medium);
            var batterySlot = PrefabUtils.AddEnergyMixin(root, "wg_grapplegun_battery_slot", TechType.Battery,
                new List<TechType> { TechType.Battery, TechType.PrecursorIonBattery });
            batterySlot.defaultBatteryCharge = 1f;
            var pickup = root.GetComponent<Pickupable>() ?? root.AddComponent<Pickupable>();
            var invItem = new InventoryItem(pickup);
            invItem.SetTechType(techType);

            root.SetActive(true);
            result.Set(root);
            yield break;
        }

        private static FMODAsset FindLaunchSound(Exosuit suit)
        {
            if (suit == null || suit.armPrefabs == null) return null;

            foreach (var arm in suit.armPrefabs)
            {
                if (arm.techType != TechType.ExosuitGrapplingArmModule || arm.prefab == null)
                    continue;

                var grappleArm = arm.prefab.GetComponent<ExosuitGrapplingArm>();
                return grappleArm != null ? grappleArm.shootSound : null;
            }

            return null;
        }

        private static void SetStasisEffects(GrappleGun gun, StasisRifle rifle)
        {
            if (rifle == null) return;
            if (rifle.drawTime > 0f) gun.drawTime = rifle.drawTime;

            var bubble = rifle.effectSpherePrefab;
            if (bubble == null) return;

            if (bubble.TryGetComponent<MeshRenderer>(out var renderer))
                gun.stasisShellMaterials = renderer.sharedMaterials;

            if (!bubble.TryGetComponent<StasisSphere>(out var sphere) || sphere.soundActivate == null)
                return;

            var sound = sphere.soundActivate;
            string eventPath = sound.asset != null ? sound.asset.path : sound.path;
            if (string.IsNullOrEmpty(eventPath)) return;

            var emitterObject = new GameObject("GrappleLatchAudio");
            emitterObject.transform.SetParent(gun.transform, false);
            var emitter = emitterObject.AddComponent<FMOD_StudioEventEmitter>();
            emitter.asset = sound.asset;
            emitter.path = eventPath;
            gun.latchSound = emitter;
        }

        private static void ConfigureFabricatorPreview(Transform model)
        {
            const float previewScale = 0.8f;
            var displayAngles = new Vector3(0f, -90f, 0f);
            Quaternion displayRotation = Quaternion.Euler(displayAngles);
            var bounds = new Bounds();
            bool hasBounds = false;

            foreach (var filter in model.GetComponentsInChildren<MeshFilter>(true))
            {
                if (filter.sharedMesh == null) continue;
                Bounds meshBounds = filter.sharedMesh.bounds;
                Matrix4x4 toModel = model.worldToLocalMatrix * filter.transform.localToWorldMatrix;
                for (int corner = 0; corner < 8; corner++)
                {
                    Vector3 point = new Vector3(
                        (corner & 1) == 0 ? meshBounds.min.x : meshBounds.max.x,
                        (corner & 2) == 0 ? meshBounds.min.y : meshBounds.max.y,
                        (corner & 4) == 0 ? meshBounds.min.z : meshBounds.max.z);
                    Vector3 displayed = displayRotation * toModel.MultiplyPoint3x4(point) * previewScale;
                    if (hasBounds) bounds.Encapsulate(displayed);
                    else
                    {
                        bounds = new Bounds(displayed, Vector3.zero);
                        hasBounds = true;
                    }
                }
            }

            if (!hasBounds) return;
            var effect = model.gameObject.AddComponent<VFXFabricating>();
            effect.eulerOffset = displayAngles;
            effect.scaleFactor = previewScale;
            effect.posOffset = new Vector3(-bounds.center.x, 0.015f - bounds.min.y, -bounds.center.z);
            effect.localMinY = bounds.min.y - 0.005f;
            effect.localMaxY = bounds.max.y + 0.005f;
        }

        private static Transform CreateHandTarget(Transform model, string name, Vector3 position)
        {
            var target = new GameObject(name).transform;
            target.SetParent(model, false);
            target.localPosition = position;
            var wrist = new GameObject("WristTarget").transform;
            wrist.SetParent(target, false);
            return wrist;
        }

        private static bool TryLoadModel(Transform root, out Transform heldMesh)
        {
            heldMesh = null;
            if (modelBundle == null)
            {
                string direction = System.IO.Path.GetDirectoryName(typeof(GrappleGunPlugin).Assembly.Location);
                if (direction == null) return false;
                string path = System.IO.Path.Combine(direction, "GrappleGunModel.bundle");
                if (!System.IO.File.Exists(path))
                {
                    Debug.LogWarning("[GrappleGun] bundle not found at " + path);
                    return false;
                }

                modelBundle = AssetBundle.LoadFromFile(path);
                if (modelBundle == null)
                {
                    Debug.LogWarning("[GrappleGun] AssetBundle.LoadFromFile returned null for " + path);
                    return false;
                }
            }

            if (modelPrefab == null)
                modelPrefab = modelBundle.LoadAsset<GameObject>("Assets/GrappleGunModel.prefab");
            if (modelPrefab == null)
            {
                Debug.LogWarning("[GrappleGun] could not find model prefab inside bundle.");
                return false;
            }

            var instance = UnityEngine.Object.Instantiate(modelPrefab, root, false);

            foreach (var col in instance.GetComponentsInChildren<Collider>(true))
                UnityEngine.Object.DestroyImmediate(col);
            foreach (var rb in instance.GetComponentsInChildren<Rigidbody>(true))
                UnityEngine.Object.DestroyImmediate(rb);

            heldMesh = instance.transform;

            return true;
        }

        private static void BuildFallbackModel(Transform root, out Transform heldMesh)
        {
            var meshGo = new GameObject("HeldMesh");
            meshGo.transform.SetParent(root, false);
            Transform p = meshGo.transform;
            CreateFallbackPart("Body", PrimitiveType.Cube,
                new Vector3(1.0f, 0.3f, 0.15f), new Vector3(0f, 0.15f, 0f), Quaternion.identity, p);
            CreateFallbackPart("MuzzleRing", PrimitiveType.Cylinder,
                new Vector3(0.09f, 0.06f, 0.09f), new Vector3(0.5f, 0.15f, 0f), Quaternion.Euler(0f, 0f, 90f), p);
            CreateFallbackPart("Grip", PrimitiveType.Capsule,
                new Vector3(0.06f, 0.14f, 0.06f), new Vector3(-0.40f, 0.05f, 0f), Quaternion.identity, p);
            heldMesh = meshGo.transform;
        }

        private static void TintModel(GameObject root, Color color)
        {
            foreach (var r in root.GetComponentsInChildren<Renderer>())
            {
                foreach (var mat in r.materials)
                {
                    mat.color = color;
                    if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", color);
                    if (mat.HasProperty("_Color")) mat.SetColor("_Color", color);
                }
            }
        }

        private static bool ApplyGameShader(GameObject root)
        {
            var std = Shader.Find("MarmosetUBER")
                      ?? Shader.Find("Diffuse")
                      ?? Shader.Find("Lambert")
                      ?? Shader.Find("Standard")
                      ?? Shader.Find("Unlit/Color");
            if (std == null)
            {
                Debug.LogWarning("[GrappleGun] No usable shader found; model may render black.");
                return false;
            }
            Texture mainTex = null;
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
                if (mainTex == null && r.sharedMaterial != null)
                    mainTex = r.sharedMaterial.mainTexture;
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
                foreach (var mat in r.materials)
                {
                    mat.shader = std;
                    mat.mainTexture = mainTex;
                }
            return mainTex != null;
        }

        private static GameObject CreateFallbackPart(
            string name, PrimitiveType type, Vector3 scale,
            Vector3 localPosition, Quaternion localRotation, Transform parent)
        {
            var p = GameObject.CreatePrimitive(type);
            p.name = name;
            p.transform.SetParent(parent, false);
            p.transform.localScale = scale;
            p.transform.localPosition = localPosition;
            p.transform.localRotation = localRotation;
            var col = p.GetComponent<Collider>();
            if (col != null) UnityEngine.Object.DestroyImmediate(col);
            return p;
        }
    }

    [HarmonyPatch(typeof(ArmsController), "Update")]
    internal static class GrappleArmPosePatch
    {
        private static void Postfix(Animator ___animator, GUIHand ___guiHand)
        {
            if (___guiHand == null || Inventory.main == null ||
                !(___guiHand.GetTool() is GrappleGun gun) || !gun.NeedsNeutralGripReference ||
                Player.main == null || Player.main.GetPDA().isInUse) return;

            SafeAnimator.SetBool(___animator, "is_underwater", false);
            SafeAnimator.SetBool(___animator, "diving", false);
            SafeAnimator.SetBool(___animator, "diving_land", false);
            SafeAnimator.SetFloat(___animator, "view_pitch", 0f);
            SafeAnimator.SetFloat(___animator, "move_speed", 0f);
            SafeAnimator.SetFloat(___animator, "move_speed_x", 0f);
            SafeAnimator.SetFloat(___animator, "move_speed_y", 0f);
            SafeAnimator.SetFloat(___animator, "move_speed_z", 0f);
        }
    }

    [HarmonyPatch]
    internal static class GrappleHolsterPatch
    {
        [HarmonyPrefix]
        [HarmonyPatch(typeof(QuickSlots), "DisposeAnimationState")]
        private static void Begin(QuickSlots __instance, string ___activeToolName)
        {
            if (!string.IsNullOrEmpty(___activeToolName))
                __instance.heldItem?.item.GetComponent<GrappleGun>()?.BeginHolsterMotion();
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(QuickSlots), "SetAnimationState")]
        private static void Cancel(QuickSlots __instance)
        {
            __instance.heldItem?.item.GetComponent<GrappleGun>()?.CancelHolsterMotion();
        }
    }

    [HarmonyPatch(typeof(GroundMotor), "ApplyGravityAndJumping")]
    internal static class GrappleGroundMovementPatch
    {
        private static void Postfix(GroundMotor __instance, ref Vector3 __result)
        {
            if (Inventory.main != null && Inventory.main.GetHeldTool() is GrappleGun gun)
                __result = gun.ApplyGroundPull(__instance, __result);
        }
    }

    [HarmonyPatch(typeof(GUIHand), "OnUpdate")]
    internal static class GrappleUseTextPatch
    {
        private static void Postfix(GUIHand __instance)
        {
            var player = __instance.player;
            if (player == null || !player.IsFreeToInteract() || player.GetPDA().isInUse ||
                AvatarInputHandler.main == null || !AvatarInputHandler.main.IsEnabled() ||
                Inventory.main == null || HandReticle.main == null ||
                !(__instance.GetTool() is GrappleGun gun)) return;

            HandReticle.main.SetTextRaw(HandReticle.TextType.Use,
                Language.main.GetFormat("PowerPercent", gun.BatteryLevel));
            HandReticle.main.SetTextRaw(HandReticle.TextType.UseSubscript, gun.GetCustomUseText());
        }
    }

    [HarmonyPatch(typeof(QuickSlots), "GetSlotProgress", new[] { typeof(int) })]
    internal static class GrappleSlotProgressPatch
    {
        private static bool Prefix(QuickSlots __instance, int slotID, ref float __result)
        {
            var item = __instance.GetSlotItem(slotID);
            if (item == null || item.techType != GrappleGunPlugin.GrappleTechType ||
                item.item == null || !item.item.TryGetComponent<GrappleGun>(out var gun)) return true;
            __result = gun.SlotProgress;
            return false;
        }
    }

    [HarmonyPatch(typeof(KnownTech), nameof(KnownTech.Contains))]
    internal static class GrappleBlueprintGate
    {
        private static void Postfix(TechType techType, ref bool __result)
        {
            if (__result && techType != TechType.None && techType == GrappleGunPlugin.GrappleTechType &&
                GameModeUtils.RequiresBlueprints())
                __result = KnownTech.Contains(TechType.ExosuitGrapplingArmModule);
        }
    }
}
