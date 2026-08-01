using System.Collections.Generic;
using SwarmUI.Core;
using SwarmUI.Utils;
using SwarmUI.Text2Image;
using SwarmUI.Builtin_ComfyUIBackend;
using SwarmUI.Media;
using Newtonsoft.Json.Linq;

// NOTE: Namespace must NOT contain "SwarmUI" (reserved for built-ins).
namespace TimsExtensions.Krea2Edit;

// NOTE: Classname must match the filename (Krea2EditExtension.cs).
public class Krea2EditExtension : Extension
{
    // ---- Parameters ----------------------------------------------------
    // Defined "public static" so other extensions/code could reference them if needed.
    // Actual registration happens in OnInit().

    public static T2IParamGroup Krea2EditGroup;

    /// <summary>Master dial for the feature. Presence of this param on the group also acts as the
    /// "is Krea2Edit enabled for this generation" signal, since the group has a single shared toggle.</summary>
    public static T2IRegisteredParam<int> Krea2EditGroundingPx;

    /// <summary>"fit" (default) resamples the source image into the target grid in pixel space
    /// (handles mismatched aspect ratios). "crop" is the legacy behavior and requires the source
    /// and output AR to already match. Free-text on purpose -- see the README note below if you'd
    /// rather make this a real dropdown via whatever your local T2IParamType exposes for enums.</summary>
    public static T2IRegisteredParam<string> Krea2EditFitMode;

    /// <summary>Reference-fidelity dial for Krea2EditModelPatch's "ref_boost" widget (primary/source image).</summary>
    public static T2IRegisteredParam<double> Krea2EditRefBoost;

    /// <summary>Same, but for the "ref_boost_a" widget (second/scene reference image).</summary>
    public static T2IRegisteredParam<double> Krea2EditRefBoostA;

    public override void OnInit()
    {
        Logs.Init("Krea2Edit extension loaded.");

        // Auto-installs (and keeps updated) the lbouaraba/comfyui-krea2edit custom node pack
        // into the user's ComfyUI custom_nodes folder, the same way SwarmUI does for any other
        // node-pack-backed feature.
        InstallableFeatures.RegisterInstallableFeature(new(
            "Krea 2 Identity Edit",
            "krea2edit",
            "https://github.com/lbouaraba/comfyui-krea2edit",
            "lbouaraba",
            AutoInstall: true
        ));

        Krea2EditGroup = new("Krea 2 Identity Edit", Toggles: true, Open: false, IsAdvanced: false);

        Krea2EditGroundingPx = T2IParamTypes.Register<int>(new(
            "Krea2Edit Grounding Resolution",
            "Resolution (in px) the source image is grounded into the text encoder at, alongside your edit instruction "
            + "(your normal Prompt box IS the edit instruction here -- write it in plain English, e.g. "
            + "'recolor the car to matte black').\n"
            + "Trained range is roughly 384-1536. Lower favors instruction adherence (good for stubborn scene changes), "
            + "higher favors identity/likeness preservation (try 1024+ for people).",
            "768",
            Min: 256,
            Max: 2048,
            Step: 64,
            Toggleable: false,
            Group: Krea2EditGroup,
            FeatureFlag: "comfyui"
        ));

        Krea2EditFitMode = T2IParamTypes.Register<string>(new(
            "Krea2Edit Fit Mode",
            "'fit' (default) resamples the source image into the output grid in pixel space, so a mismatched "
            + "source/output aspect ratio is handled automatically. 'crop' is the older behavior and expects the "
            + "source and output AR to already match -- use it only if you're pairing this with pre-v1.2 weights.\n"
            + "Valid values: fit, crop",
            "fit",
            Toggleable: false,
            Group: Krea2EditGroup,
            FeatureFlag: "comfyui"
        ));

        Krea2EditRefBoost = T2IParamTypes.Register<double>(new(
            "Krea2Edit Ref Boost",
            "Reference-fidelity dial for the primary/source image (or the person, when a second reference is used). "
            + "1.0 = neutral (v1.1 behavior). Higher pulls harder toward the reference's exact appearance -- the "
            + "node pack's own preset workflow uses 4.0 as a 'stronger likeness' recommendation. Above ~10, "
            + "removals/replacements start failing (over-copy). Below 1.0 loosens/suppresses the reference.",
            "1.0",
            Min: 0,
            Max: 20,
            Step: 0.1,
            Toggleable: false,
            Group: Krea2EditGroup,
            FeatureFlag: "comfyui"
        ));

        Krea2EditRefBoostA = T2IParamTypes.Register<double>(new(
            "Krea2Edit Ref Boost (Second Reference)",
            "Same fidelity dial as Ref Boost, but for the second reference image (the scene, in a person+scene "
            + "two-input edit). Only relevant when a second Prompt Image is provided. 1.0 = neutral.",
            "1.0",
            Min: 0,
            Max: 20,
            Step: 0.1,
            Toggleable: false,
            Group: Krea2EditGroup,
            FeatureFlag: "comfyui"
        ));

        // NOTE: this is the WorkflowGenerator hook. Per SwarmUI's own priority bands, LoRA
        // application happens around -15..-10, prompt/conditioning setup around -9..-5, the
        // KSampler itself around -4..0, and post-processing/save at 1..10. This step MUST land
        // in the -9..-5 window: after LoRAs are attached to the model (or the identity-edit LoRA
        // wouldn't be in the model we're patching) but before the sampler is built (or our
        // FinalPrompt/FinalNegativePrompt/CurrentModel updates get ignored -- an earlier version
        // of this file used priority 7, which is the post-processing range, and the patch nodes
        // ended up created but never actually wired into the sampler as a result).
        WorkflowGenerator.AddStep(g =>
        {
            // Group not enabled for this generation -> don't touch anything.
            if (!g.UserInput.TryGet(Krea2EditGroundingPx, out int groundingPx))
            {
                return;
            }

            // Krea2Edit is an image-editing feature, so it sources its image(s) from the same place
            // SwarmUI's other reference-image-driven edit features (Kontext, OmniGen, Qwen-Image-Edit,
            // and presumably Base2Edit / Krea Gone Wild) do: the Prompt Images / reference-image slot,
            // NOT the Init Image toggle. Index 0 = the image being edited; index 1 (optional) = the
            // second reference for two-input person-into-scene edits.
            if (!g.UserInput.TryGet(T2IParamTypes.PromptImages, out List<Image> refImages) || refImages.Count == 0)
            {
                Logs.Warning("Krea2Edit is enabled but no reference image was provided -- skipping the edit patch. "
                    + "Add your source image via the Prompt Images / reference-image input, not Init Image.");
                return;
            }

            string fitMode = g.UserInput.Get(Krea2EditFitMode, "fit");
            string instruction = g.UserInput.Get(T2IParamTypes.Prompt, "");

            JArray sourceImg = g.GetPromptImage(true);
            JArray vae = g.CurrentVae.Path;

            JArray secondRefImg = null;
            if (refImages.Count > 1)
            {
                secondRefImg = g.GetPromptImage(true, false, 1);
            }

            // --- VAE-encode the reference(s) for the model patch's in-context latent tokens ---
            string sourceLatentNode = g.CreateNode("VAEEncode", new JObject()
            {
                ["pixels"] = sourceImg,
                ["vae"] = vae
            });

            JArray sourceLatentBPath = null;
            if (secondRefImg is not null)
            {
                string sourceLatentBNode = g.CreateNode("VAEEncode", new JObject()
                {
                    ["pixels"] = secondRefImg,
                    ["vae"] = vae
                });
                sourceLatentBPath = WorkflowGenerator.NodePath(sourceLatentBNode, 0);
            }

            // --- Krea2EditModelPatch: wraps the (already-LoRA'd) model with the in-context source tokens ---
            double refBoost = g.UserInput.Get(Krea2EditRefBoost, 1.0);
            double refBoostA = g.UserInput.Get(Krea2EditRefBoostA, 1.0);
            JObject patchInputs = new()
            {
                ["model"] = g.CurrentModel.Path,
                ["source_latent"] = WorkflowGenerator.NodePath(sourceLatentNode, 0),
                ["fit_mode"] = fitMode,
                ["ref_boost"] = refBoost,
                ["ref_boost_a"] = refBoostA
            };
            if (sourceLatentBPath is not null)
            {
                patchInputs["source_latent_b"] = sourceLatentBPath;
            }
            if (fitMode == "fit")
            {
                // Blur-proof pixel path: give the raw image + VAE and let the node resample to the
                // target grid itself, instead of relying on a pre-matched aspect ratio.
                patchInputs["vae"] = vae;
                patchInputs["source_image"] = sourceImg;
                if (secondRefImg is not null)
                {
                    patchInputs["source_image_b"] = secondRefImg;
                }
            }
            string patchNode = g.CreateNode("Krea2EditModelPatch", patchInputs);
            g.CurrentModel = new WGNodeData(WorkflowGenerator.NodePath(patchNode, 0), g, WGNodeData.DT_MODEL, g.CurrentCompat());

            // --- Krea2EditGroundedEncode: replaces the stock CLIPTextEncode for positive AND negative ---
            JObject posEncodeInputs = new()
            {
                ["clip"] = g.CurrentTextEnc.Path,
                ["image"] = sourceImg,
                ["prompt"] = instruction,
                ["grounding_px"] = groundingPx
            };
            if (secondRefImg is not null)
            {
                posEncodeInputs["image_b"] = secondRefImg;
            }
            string posEncodeNode = g.CreateNode("Krea2EditGroundedEncode", posEncodeInputs);
            g.FinalPrompt = WorkflowGenerator.NodePath(posEncodeNode, 0);

            // Trained unconditional: same image(s), empty instruction. Only really matters when CFG > 1
            // (the Raw model / non-Turbo path), but cheap enough to always create.
            JObject negEncodeInputs = new()
            {
                ["clip"] = g.CurrentTextEnc.Path,
                ["image"] = sourceImg,
                ["prompt"] = "",
                ["grounding_px"] = groundingPx
            };
            if (secondRefImg is not null)
            {
                negEncodeInputs["image_b"] = secondRefImg;
            }
            string negEncodeNode = g.CreateNode("Krea2EditGroundedEncode", negEncodeInputs);
            g.FinalNegativePrompt = WorkflowGenerator.NodePath(negEncodeNode, 0);
        }, -6);
    }
}
