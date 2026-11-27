using Semaphore.Core;
using Semaphore.Tests.Support;

namespace Semaphore.Tests.Terminal;

public class BackendSelectionTests
{
    [Theory]
    [InlineData(false, BackendKind.Tmux)]
    [InlineData(true, BackendKind.Native)]
    public void Sans_variable_ni_preference_le_defaut_depend_de_la_plateforme(bool windows, BackendKind expected)
    {
        var choice = BackendSelection.Resolve(null, null, windows);

        Assert.Equal(expected, choice.Kind);
        Assert.Equal(BackendOrigin.Default, choice.Origin);
    }

    [Fact]
    public void La_preference_l_emporte_sur_le_defaut_et_la_variable_sur_la_preference()
    {
        var preferred = BackendSelection.Resolve(null, BackendKind.Native, windows: false);
        var forced = BackendSelection.Resolve("tmux", BackendKind.Native, windows: true);

        Assert.Equal((BackendKind.Native, BackendOrigin.Preference), (preferred.Kind, preferred.Origin));
        Assert.Equal((BackendKind.Tmux, BackendOrigin.Environment), (forced.Kind, forced.Origin));
        Assert.Equal("tmux", forced.Name);
    }

    [Theory]
    [InlineData("native", BackendKind.Native)]
    [InlineData("NATIVE", BackendKind.Native)]
    [InlineData(" natif ", BackendKind.Native)]
    [InlineData("Tmux", BackendKind.Tmux)]
    public void Les_valeurs_connues_sont_reconnues_sans_tenir_compte_de_la_casse(string text, BackendKind expected)
    {
        Assert.True(BackendSelection.TryParse(text, out var kind));
        Assert.Equal(expected, kind);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("screen")]
    public void Une_valeur_inconnue_est_ignoree_et_la_source_suivante_s_applique(string? text)
    {
        Assert.False(BackendSelection.TryParse(text, out _));

        var choice = BackendSelection.Resolve(text, BackendKind.Native, windows: false);

        Assert.Equal((BackendKind.Native, BackendOrigin.Preference), (choice.Kind, choice.Origin));
    }

    [Fact]
    public void Le_choix_du_backend_est_memorise_sans_perdre_la_densite_et_inversement()
    {
        using var dir = new TempDir();
        var store = new PreferencesStore(dir.Combine("cfg"));

        store.Save(new UserPreferences(DensityMode.Compact));
        store.Update(p => p with { Backend = BackendKind.Native });
        var afterBackend = new PreferencesStore(dir.Combine("cfg")).Load();
        store.Update(p => p with { Density = DensityMode.Roomy });
        var afterDensity = new PreferencesStore(dir.Combine("cfg")).Load();
        store.Update(p => p with { Backend = null });
        var cleared = new PreferencesStore(dir.Combine("cfg")).Load();

        Assert.Equal(new UserPreferences(DensityMode.Compact, BackendKind.Native), afterBackend);
        Assert.Equal(new UserPreferences(DensityMode.Roomy, BackendKind.Native), afterDensity);
        Assert.Equal(new UserPreferences(DensityMode.Roomy, null), cleared);
    }

    [Fact]
    public void Un_fichier_d_avant_le_backend_ou_une_valeur_invalide_restent_lisibles()
    {
        using var dir = new TempDir();
        Directory.CreateDirectory(dir.Combine("cfg"));
        var file = Path.Combine(dir.Combine("cfg"), "prefs.json");

        File.WriteAllText(file, "{\"density\":\"compact\"}");
        var old = new PreferencesStore(dir.Combine("cfg")).Load();
        File.WriteAllText(file, "{\"density\":\"compact\",\"backend\":\"screen\"}");
        var invalid = new PreferencesStore(dir.Combine("cfg")).Load();
        File.WriteAllText(file, "{\"backend\":\"native\"}");
        var onlyBackend = new PreferencesStore(dir.Combine("cfg")).Load();

        Assert.Equal(new UserPreferences(DensityMode.Compact, null), old);
        Assert.Equal(new UserPreferences(DensityMode.Compact, null), invalid);
        Assert.Equal(new UserPreferences(DensityMode.Auto, BackendKind.Native), onlyBackend);
    }

    [Fact]
    public void Le_panneau_d_attache_est_affiche_par_defaut_et_son_masquage_est_memorise_sans_perdre_le_reste()
    {
        using var dir = new TempDir();
        var store = new PreferencesStore(dir.Combine("cfg"));
        var initial = store.Load();

        store.Save(new UserPreferences(DensityMode.Compact, BackendKind.Native));
        store.Update(p => p with { AttachPanel = false });
        var hidden = new PreferencesStore(dir.Combine("cfg")).Load();
        store.Update(p => p with { AttachPanel = true });
        var shown = new PreferencesStore(dir.Combine("cfg")).Load();

        Assert.True(initial.AttachPanel);
        Assert.True(initial.AttachMouse); // la capture de la souris est active par défaut
        Assert.Equal(new UserPreferences(DensityMode.Compact, BackendKind.Native, AttachPanel: false), hidden);
        Assert.Equal(new UserPreferences(DensityMode.Compact, BackendKind.Native), shown);
    }
}
