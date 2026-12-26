using System;
using System.Collections.Generic;
using MelonLoader;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Rendering.PostProcessing;
using UnityEngine.UI;
using static UnityEngine.Object;

[assembly: MelonInfo(typeof(GrannyMinimim), "Granny minimim", "1.2.0", "local.granny.minimim")]
[assembly: MelonGame("Omega Mega Gigal Intel", "Granny: Legacy")]

public sealed partial class GrannyMinimim : MelonMod
{
    private bool selected;
    private const string Pref="local.granny.minimim.enabled";
    private Il2Cpp.MainMenu menu;
    private float nextLookup;

    private bool initialized;
    partial void BeforeRead();
    private void ReadMode(){
        BeforeRead();
        initialized=true;
        // Match the enabled setting from the Legacy 1.9.0 profile on first use.
        selected=PlayerPrefs.GetInt(Pref,1)==1;
    }

    public override void OnSceneWasInitialized(int index,string name){
        menu=null;
        nextLookup=0;
    }

    private void UpdateSlider(){
        if(!menu){
            if(Time.unscaledTime<nextLookup)return;
            nextLookup=Time.unscaledTime+0.5f;
            if(SceneManager.GetActiveScene().name!="Menu")return;
            menu=FindObjectOfType<Il2Cpp.MainMenu>(true);
            if(!menu || !menu.Quality || !menu.Quality_Text){menu=null;return;}
            menu.Quality.minValue=-1;
            if(selected){
                menu.Quality.SetValueWithoutNotify(-1);
                ApplyMinimum();
            }
        }
        var slider=menu.Quality;
        if(!slider)return;
        bool active=slider.value<-.5f;
        if(selected!=active){
            selected=active;
            if(active)ApplyMinimum();
            else{
                ResetTextures();
                menu.ApplyMenuState();
            }
            PlayerPrefs.SetInt(Pref,active?1:0);
            PlayerPrefs.Save();
        }
        if(active && menu.Quality_Text && menu.Quality_Text.text!="Texture quality (minimim)")
            menu.Quality_Text.text="Texture quality (minimim)";
    }

    private static void ApplyMinimum(){
        PlayerPrefs.SetInt("Quality",0);
        if(QualitySettings.GetQualityLevel()!=0)QualitySettings.SetQualityLevel(0,false);
    }

    partial void Probe();
    public override void OnLateUpdate(){
        if(!initialized)ReadMode();
        UpdateSlider();
        LateUpdate();
        Probe();
    }
    private static readonly string[] CommonProperties = {
        "_MainTex", "_BaseMap", "_BaseColorMap", "_Albedo", "_BumpMap", "_NormalMap",
        "_SpecGlossMap", "_MetallicGlossMap", "_OcclusionMap", "_EmissionMap",
        "_DetailAlbedoMap", "_DetailNormalMap", "_DetailMask", "_ParallaxMap",
        "_LightMap", "_Lightmap", "_Tex", "_FrontTex", "_BackTex", "_LeftTex",
        "_RightTex", "_UpTex", "_DownTex", "_ReflectionTex", "_RefractionTex"
    };

    private readonly Dictionary<int, Texture2D> textureCopies = new Dictionary<int, Texture2D>();
    private readonly List<Texture2D> spriteTextures = new List<Texture2D>();
    private readonly Dictionary<int, Sprite> spriteCopies = new Dictionary<int, Sprite>();
    private readonly HashSet<int> seenMaterials = new HashSet<int>();
    private readonly HashSet<int> seenImages = new HashSet<int>();
    private readonly HashSet<int> replacements = new HashSet<int>();
    private readonly List<Action> restore = new List<Action>();
    // Keep originals alive until the scene transition restores shared materials.
    private readonly List<UnityEngine.Object> retained = new List<UnityEngine.Object>();
    private void Retain(UnityEngine.Object item)
    {
        if ((item.hideFlags & HideFlags.DontUnloadUnusedAsset) != 0) return;
        item.hideFlags |= HideFlags.DontUnloadUnusedAsset;
        retained.Add(item);
    }
    private readonly Queue<Material> materialQueue = new Queue<Material>();
    private readonly Queue<Graphic> imageQueue = new Queue<Graphic>();
    private int scene = -1;
    private float scanAt;
    private bool shaderEnumerationUnavailable;
    private bool reportedError;
    private bool lightmapsChecked;
    private int lastReported;
    private bool effectsReduced;
    private int originalQualityLevel;
    private ShadowQuality originalShadows;
    private bool originalFog;
    private readonly List<PostProcessLayer> disabledLayers = new List<PostProcessLayer>();



    private void LateUpdate()
    {
        int currentScene = SceneManager.GetActiveScene().handle;
        if (scene != currentScene || !selected)
        {
            if (scene != currentScene || effectsReduced || restore.Count != 0 || materialQueue.Count != 0 || imageQueue.Count != 0)
                ResetTextures();
            scene = currentScene;
        }

        if (!selected)
            return;

        DisableShadowsAndFog();

        if (Time.unscaledTime >= scanAt)
        {
            scanAt = Time.unscaledTime + 4f;
            CollectTextures();
            DisablePostProcessing();
        }

        int budget = 6;
        while (budget-- > 0 && materialQueue.Count > 0)
        {
            var material = materialQueue.Dequeue();
            if (material == null)
                continue;

            try { ReduceMaterial(material); }
            catch (Exception error) { ReportError(error); }
        }

        if (imageQueue.Count > 0)
        {
            var graphic = imageQueue.Dequeue();
            if (graphic != null)
            {
                try { ReduceImage(graphic); }
                catch (Exception error) { ReportError(error); }
            }
        }

        if (materialQueue.Count == 0 && imageQueue.Count == 0 && restore.Count != lastReported)
        {
            lastReported = restore.Count;
            LoggerInstance.Msg("minimim: " + restore.Count +
                " texture bindings reduced using " + textureCopies.Count + " cached 4x4 textures");
        }
    }

    private void CollectTextures()
    {
        if (!lightmapsChecked)
        {
            lightmapsChecked = true;
            try { ReduceLightmaps(); }
            catch (Exception error) { ReportError(error); }
        }
        foreach (var material in Resources.FindObjectsOfTypeAll<Material>())
        {
            if (material != null && seenMaterials.Add(material.GetInstanceID()))
                materialQueue.Enqueue(material);
        }

        // Gameplay sprite images are reduced separately; font atlases are never materials here.
        if (SceneManager.GetActiveScene().buildIndex != 1)
            return;

        foreach (var graphic in Resources.FindObjectsOfTypeAll<Graphic>())
        {
            if (graphic != null && graphic.gameObject.scene.handle == scene &&
                seenImages.Add(graphic.GetInstanceID()))
                imageQueue.Enqueue(graphic);
        }
    }

    private void ReduceLightmaps()
    {
        var maps = LightmapSettings.lightmaps;
        if (maps == null || maps.Length == 0)
            return;

        int count = 0;
        for (int i = 0; i < maps.Length; i++)
        {
            var map = maps[i];
            if (map == null)
                continue;

            var color = map.lightmapColor;
            var direction = map.lightmapDir;
            var mask = map.shadowMask;
            var smallColor = SmallTexture(color);
            var smallDirection = SmallTexture(direction);
            var smallMask = SmallTexture(mask);
            if (smallColor == null && smallDirection == null && smallMask == null)
                continue;

            if (smallColor != null)
                map.lightmapColor = smallColor;
            if (smallDirection != null)
                map.lightmapDir = smallDirection;
            if (smallMask != null)
                map.shadowMask = smallMask;

            count++;
            restore.Add(() => {
                if (map.lightmapColor == smallColor && smallColor != null)
                    map.lightmapColor = color;
                if (map.lightmapDir == smallDirection && smallDirection != null)
                    map.lightmapDir = direction;
                if (map.shadowMask == smallMask && smallMask != null)
                    map.shadowMask = mask;
            });
        }

        if (count > 0)
        {
            LightmapSettings.lightmaps = maps;
            restore.Insert(restore.Count - count, () => {
                if (SceneManager.GetActiveScene().handle == scene)
                    LightmapSettings.lightmaps = maps;
            });
        }
        LoggerInstance.Msg("minimim: " + count + " lightmaps reduced");
    }
    private void ReduceMaterial(Material material)
    {
        var shader = material.shader;
        if (shader == null || shader.name.IndexOf("TextMeshPro", StringComparison.OrdinalIgnoreCase) >= 0 ||
            shader.name.StartsWith("UI/", StringComparison.Ordinal) ||
            shader.name.StartsWith("Hidden/", StringComparison.Ordinal))
            return;

        if (!shaderEnumerationUnavailable)
        {
            try
            {
                foreach (var property in material.GetTexturePropertyNames())
                    ReduceSlot(material, property);
                return;
            }
            catch (NotSupportedException)
            {
                shaderEnumerationUnavailable = true;
            }
        }

        foreach (var property in CommonProperties)
            if (material.HasProperty(property))
                ReduceSlot(material, property);
    }

    private void ReduceSlot(Material material, string property)
    {
        var original = material.GetTexture(property);
        var small = SmallTexture(original);
        if (small == null)
            return;

        material.SetTexture(property, small);
        restore.Add(() => {
            if (material != null && material.GetTexture(property) == small)
                material.SetTexture(property, original);
        });
    }

    private void ReduceImage(Graphic graphic)
    {
        var raw = graphic.TryCast<RawImage>();
        if (raw != null)
        {
            var original = raw.texture;
            var small = SmallTexture(original);
            if (small != null)
            {
                raw.texture = small;
                restore.Add(() => {
                    if (raw != null && raw.texture == small)
                        raw.texture = original;
                });
            }
            return;
        }

        var image = graphic.TryCast<Image>();
        if (image == null)
            return;
        var sprite = image.overrideSprite;
        if (sprite == null)
            return;

        Sprite smallSprite;
        int id = sprite.GetInstanceID();
        if (!spriteCopies.TryGetValue(id, out smallSprite))
        {
            // Packed sprites can throw for textureRect; their atlas layout must be retained.
            if (sprite.packed)
                return;
            var source = sprite.texture;
            var rect = sprite.textureRect;
            if (source == null || rect.width < 1 || rect.height < 1)
                return;

            var scale = new Vector2(rect.width / source.width, rect.height / source.height);
            var offset = new Vector2(rect.x / source.width, rect.y / source.height);
            var texture = CreateSmall(source, scale, offset);
            var pivot = new Vector2(sprite.pivot.x / sprite.rect.width, sprite.pivot.y / sprite.rect.height);
            smallSprite = Sprite.Create(texture, new Rect(0, 0, 4, 4), pivot,
                sprite.pixelsPerUnit * 4f / sprite.rect.height, 0, SpriteMeshType.FullRect);
            if (smallSprite == null)
            {
                Destroy(texture);
                return;
            }
            spriteCopies.Add(id, smallSprite);
            Retain(sprite);
            spriteTextures.Add(texture);
        }

        image.overrideSprite = smallSprite;
        restore.Add(() => {
            if (image != null && image.overrideSprite == smallSprite)
                image.overrideSprite = sprite;
        });
    }

    private Texture2D SmallTexture(Texture original)
    {
        if (original == null || original.TryCast<Texture2D>() == null ||
            replacements.Contains(original.GetInstanceID()) ||
            (original.width == 4 && original.height == 4))
            return null;

        int id = original.GetInstanceID();
        Texture2D small;
        if (!textureCopies.TryGetValue(id, out small))
        {
            small = CreateSmall(original, Vector2.one, Vector2.zero);
            textureCopies.Add(id, small);
            Retain(original);
            replacements.Add(small.GetInstanceID());
        }
        return small;
    }

    private static Texture2D CreateSmall(Texture source, Vector2 scale, Vector2 offset)
    {
        var previous = RenderTexture.active;
        var buffer = RenderTexture.GetTemporary(4, 4, 0, RenderTextureFormat.ARGB32);
        var texture = new Texture2D(4, 4, TextureFormat.RGBA32, false);
        try
        {
            Graphics.Blit(source, buffer, scale, offset);
            RenderTexture.active = buffer;
            texture.ReadPixels(new Rect(0, 0, 4, 4), 0, 0, false);
            texture.Apply(false, true);
            texture.filterMode = FilterMode.Point;
            texture.wrapMode = source.wrapMode;
            return texture;
        }
        catch
        {
            Destroy(texture);
            throw;
        }
        finally
        {
            RenderTexture.active = previous;
            RenderTexture.ReleaseTemporary(buffer);
        }
    }

    private void ReportError(Exception error)
    {
        if (reportedError)
            return;
        reportedError = true;
        LoggerInstance.Warning("minimim could not replace a texture: " + error);
    }

    private void DisableShadowsAndFog()
    {
        int qualityLevel = QualitySettings.GetQualityLevel();
        if (!effectsReduced || originalQualityLevel != qualityLevel)
        {
            originalQualityLevel = qualityLevel;
            originalShadows = QualitySettings.shadows;
        }

        if (!effectsReduced)
        {
            originalFog = RenderSettings.fog;
            effectsReduced = true;
        }

        if (QualitySettings.shadows != ShadowQuality.Disable)
            QualitySettings.shadows = ShadowQuality.Disable;
        if (RenderSettings.fog)
            RenderSettings.fog = false;
    }

    private void DisablePostProcessing()
    {
        int count = 0;
        foreach (var layer in Resources.FindObjectsOfTypeAll<PostProcessLayer>())
        {
            if (layer == null || !layer.gameObject.scene.IsValid() || !layer.enabled)
                continue;

            if (!disabledLayers.Contains(layer))
                disabledLayers.Add(layer);
            layer.enabled = false;
            count++;
        }

        if (count > 0)
            LoggerInstance.Msg("minimim: shadows and fog off, disabled " +
                count + " Unity post-processing layers");
    }

    private void RestoreRendering()
    {
        if (!effectsReduced)
            return;

        if (QualitySettings.GetQualityLevel() == originalQualityLevel)
            QualitySettings.shadows = originalShadows;
        if (SceneManager.GetActiveScene().handle == scene)
            RenderSettings.fog = originalFog;
        foreach (var layer in disabledLayers)
            if (layer != null)
                layer.enabled = true;
        disabledLayers.Clear();
        effectsReduced = false;
    }
    private void ResetTextures()
    {
        RestoreRendering();
        for (int i = restore.Count - 1; i >= 0; i--)
        {
            try { restore[i](); }
            catch (Exception error) { ReportError(error); }
        }
        restore.Clear();
        foreach (var item in retained)
            if (item != null) item.hideFlags &= ~HideFlags.DontUnloadUnusedAsset;
        retained.Clear();

        foreach (var sprite in spriteCopies.Values)
            if (sprite != null)
                Destroy(sprite);

        // A scene change can destroy sprites before this component sees them.
        // Keep their textures separately so cleanup never dereferences a destroyed sprite.
        foreach (var texture in spriteTextures)
            if (texture != null)
                Destroy(texture);
        spriteTextures.Clear();

        foreach (var texture in textureCopies.Values)
            if (texture != null)
                Destroy(texture);
        textureCopies.Clear();
        spriteCopies.Clear();
        seenMaterials.Clear();
        seenImages.Clear();
        replacements.Clear();
        materialQueue.Clear();
        imageQueue.Clear();
        lightmapsChecked = false;
        scanAt = 0;
        lastReported = 0;
    }
}




