using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace DiskInsertTool
{
    sealed class PartChoice
    {
        public ModelDoc2 Part { get; }

        public PartChoice(ModelDoc2 part)
        {
            Part = part;
        }

        public override string ToString() => Part == null ? "Create new part" : Part.GetTitle();
    }

    sealed class CadHandlingOption
    {
        public string Value { get; }
        public string Label { get; }

        public CadHandlingOption(string value, string label)
        {
            Value = value;
            Label = label;
        }

        public override string ToString() => Label;
    }

    public sealed class BuildForm : Form
    {
        readonly SwSession _sw;
        ModuleParams _prm;
        string _yamlPath;
        readonly string _exeDir;
        readonly TableLayoutPanel _stageTable;
        readonly Label _documentLabel;
        readonly Label _statusLabel;
        readonly Button _runAllButton;
        readonly ComboBox _partSelectionCombo;
        readonly ComboBox _cadHandlingCombo;
        readonly CheckBox _saveScreenshotCheckBox;
        readonly List<Button> _stageButtons = new List<Button>();
        readonly Dictionary<int, Label> _completionChecks = new Dictionary<int, Label>();
        readonly Dictionary<string, TextBox> _numericInputs = new Dictionary<string, TextBox>();
        readonly ToolTip _toolTip = new ToolTip();
        readonly List<Button> _configButtons = new List<Button>();
        int _configSnapshotCount;
        ModelDoc2 _part;
        bool _running;

        public BuildForm(SwSession sw, ModuleParams prm, string yamlPath, string exeDir)
        {
            _sw = sw;
            _prm = prm;
            _yamlPath = yamlPath;
            _exeDir = exeDir;

            Text = "Disk Insert Geometry Builder";
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(850, 760);
            Size = new Size(980, 850);
            Font = new Font("Segoe UI", 9F);

            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 6,
                Padding = new Padding(12)
            };
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(root);

            var topPanel = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2 };
            topPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            topPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            _runAllButton = new Button
            {
                Text = "Run all steps",
                AutoSize = true,
                Padding = new Padding(12, 6, 12, 6),
                BackColor = Color.FromArgb(220, 235, 250),
                Margin = new Padding(0, 0, 16, 8)
            };
            _runAllButton.Click += async (s, e) => await RunAll();
            topPanel.Controls.Add(_runAllButton, 0, 0);
            topPanel.SetColumnSpan(_runAllButton, 2);
            var yamlPanel = new FlowLayoutPanel
            {
                AutoSize = true,
                WrapContents = true,
                Margin = new Padding(0, 0, 0, 5)
            };
            var loadYamlButton = new Button { Text = "Load YAML...", AutoSize = true };
            loadYamlButton.Click += (s, e) => LoadYaml();
            var saveYamlButton = new Button { Text = "Save config snapshot", AutoSize = true };
            saveYamlButton.Click += (s, e) => SaveConfigSnapshot();
            _configButtons.Add(loadYamlButton);
            _configButtons.Add(saveYamlButton);
            yamlPanel.Controls.Add(loadYamlButton);
            yamlPanel.Controls.Add(saveYamlButton);
            topPanel.Controls.Add(yamlPanel, 0, 1);
            topPanel.SetColumnSpan(yamlPanel, 2);
            var partChoicePanel = new FlowLayoutPanel
            {
                AutoSize = true,
                WrapContents = false,
                Margin = new Padding(0, 0, 16, 5)
            };
            partChoicePanel.Controls.Add(new Label
            {
                Text = "Part document selection:",
                AutoSize = true,
                Margin = new Padding(0, 9, 6, 0)
            });
            _partSelectionCombo = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Width = 260,
                Margin = new Padding(0, 5, 6, 0)
            };
            _partSelectionCombo.DropDown += (s, e) => RefreshPartList();
            _partSelectionCombo.SelectedIndexChanged += SelectPartFromMenu;
            _toolTip.SetToolTip(_partSelectionCombo,
                "Choose Create new part or an open SOLIDWORKS part. The list refreshes when opened.");
            partChoicePanel.Controls.Add(_partSelectionCombo);
            topPanel.Controls.Add(partChoicePanel, 0, 2);
            _documentLabel = new Label
            {
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Text = "No current part. Use step 0 to create one, or activate a part in SOLIDWORKS.",
                Margin = new Padding(0, 0, 0, 8)
            };
            topPanel.Controls.Add(_documentLabel, 0, 3);
            topPanel.SetColumnSpan(_documentLabel, 2);
            root.Controls.Add(topPanel, 0, 0);

            var outputPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                WrapContents = true,
                Margin = new Padding(0, 0, 0, 6)
            };
            outputPanel.Controls.Add(new Label
            {
                AutoSize = true,
                Text = "CAD file after build:",
                Margin = new Padding(0, 7, 5, 0)
            });
            _cadHandlingCombo = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Width = 245,
                Margin = new Padding(0, 3, 20, 0)
            };
            _cadHandlingCombo.Items.Add(new CadHandlingOption("save_close", "Save and close"));
            _cadHandlingCombo.Items.Add(new CadHandlingOption("discard", "Close without saving"));
            _cadHandlingCombo.Items.Add(new CadHandlingOption("save_open", "Save and keep open"));
            _cadHandlingCombo.Items.Add(new CadHandlingOption("keep_open_nosave", "Keep open without saving"));
            _cadHandlingCombo.SelectedIndex = Array.FindIndex(
                Enumerable.Range(0, _cadHandlingCombo.Items.Count).ToArray(),
                i => ((CadHandlingOption)_cadHandlingCombo.Items[i]).Value == _prm.CadFileHandlingAfterBuild);
            if (_cadHandlingCombo.SelectedIndex < 0) _cadHandlingCombo.SelectedIndex = 0;
            outputPanel.Controls.Add(_cadHandlingCombo);
            _saveScreenshotCheckBox = new CheckBox
            {
                Text = "Save isometric screenshot",
                Checked = _prm.SaveScreenshotAfterBuild,
                AutoSize = true,
                Margin = new Padding(0, 7, 0, 0)
            };
            outputPanel.Controls.Add(_saveScreenshotCheckBox);
            root.Controls.Add(outputPanel, 0, 1);

            var divider = new Label
            {
                Dock = DockStyle.Fill,
                Height = 2,
                BackColor = SystemColors.ControlDark,
                Margin = new Padding(0, 6, 0, 10)
            };
            root.Controls.Add(divider, 0, 2);

            var stepHeading = new Label
            {
                AutoSize = true,
                Font = new Font(Font, FontStyle.Bold),
                Text = "Step-by-step build",
                Margin = new Padding(0, 0, 0, 6)
            };
            root.Controls.Add(stepHeading, 0, 3);

            var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
            _stageTable = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                ColumnCount = 3,
                Padding = new Padding(0, 0, 12, 0)
            };
            _stageTable.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 285));
            _stageTable.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 30));
            _stageTable.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            scroll.Controls.Add(_stageTable);
            root.Controls.Add(scroll, 0, 4);

            _statusLabel = new Label
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                MaximumSize = new Size(900, 0),
                Text = "Ready. Run steps in order; each step expects the preceding geometry to exist.",
                Margin = new Padding(0, 10, 0, 0)
            };
            root.Controls.Add(_statusLabel, 0, 5);

            BuildStageRows();
            RefreshPartList();
            FormClosed += (s, e) => Log.Info("Geometry builder GUI closed.");
        }

        void BuildStageRows()
        {
            foreach (var stage in BuildStages.All)
            {
                int row = _stageTable.RowCount++;
                _stageTable.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                var button = new Button
                {
                    Text = stage.ButtonText,
                    TextAlign = ContentAlignment.MiddleLeft,
                    Dock = DockStyle.Fill,
                    Height = 48,
                    Margin = new Padding(0, 2, 12, 2),
                    Tag = stage.Number
                };
                button.Click += async (s, e) => await RunSingleStage(stage.Number);
                _toolTip.SetToolTip(button, stage.Description);
                _stageButtons.Add(button);
                _stageTable.Controls.Add(button, 0, row);

                var check = new Label
                {
                    Text = "✓",
                    Font = new Font("Segoe UI", 18F, FontStyle.Bold),
                    ForeColor = Color.ForestGreen,
                    TextAlign = ContentAlignment.MiddleCenter,
                    Dock = DockStyle.Fill,
                    Visible = false,
                    Margin = new Padding(0)
                };
                _completionChecks[stage.Number] = check;
                _stageTable.Controls.Add(check, 1, row);

                var config = CreateStageConfiguration(stage.Number);
                config.Dock = DockStyle.Fill;
                config.Margin = new Padding(0, 2, 0, 2);
                _stageTable.Controls.Add(config, 2, row);
            }
        }

        Control CreateStageConfiguration(int stage)
        {
            var panel = new FlowLayoutPanel
            {
                AutoSize = true,
                WrapContents = true,
                FlowDirection = FlowDirection.LeftToRight,
                MinimumSize = new Size(0, 48)
            };
            switch (stage)
            {
                case 1:
                    AddNumericField(panel, "Height", nameof(ModuleParams.CorrugationHeight), _prm.CorrugationHeight);
                    AddNumericField(panel, "Pitch", nameof(ModuleParams.CorrugationPitch), _prm.CorrugationPitch);
                    AddNumericField(panel, "Corrugation radius", nameof(ModuleParams.CorrugationFilletRadius), _prm.CorrugationFilletRadius);
                    AddNumericField(panel, "Wall out", nameof(ModuleParams.ThinWallOut), _prm.ThinWallOut);
                    AddNumericField(panel, "Wall in", nameof(ModuleParams.ThinWallIn), _prm.ThinWallIn);
                    break;
                case 3:
                    AddNumericField(panel, "Outer radius", nameof(ModuleParams.RingOuterRadius), _prm.RingOuterRadius);
                    break;
                case 11:
                    AddNumericField(panel, "Boss diameter", nameof(ModuleParams.InletBossOuterDiameter), _prm.InletBossOuterDiameter);
                    AddNumericField(panel, "Clearance diameter", nameof(ModuleParams.InletClearanceHoleDiameter), _prm.InletClearanceHoleDiameter);
                    break;
                case 12:
                    AddNumericField(panel, "External fillet", nameof(ModuleParams.ExternalFilletRadius), _prm.ExternalFilletRadius);
                    AddNumericField(panel, "Internal fillet", nameof(ModuleParams.InternalFilletRadius), _prm.InternalFilletRadius);
                    AddNumericField(panel, "Chamfer X", nameof(ModuleParams.GlueJointChamferLengthX), _prm.GlueJointChamferLengthX);
                    AddNumericField(panel, "Chamfer Y", nameof(ModuleParams.GlueJointChamferHeightY), _prm.GlueJointChamferHeightY);
                    break;
                default:
                    panel.Controls.Add(new Label
                    {
                        AutoSize = true,
                        ForeColor = SystemColors.GrayText,
                        Text = "No stage-specific settings yet",
                        Margin = new Padding(3, 14, 3, 3)
                    });
                    break;
            }
            return panel;
        }

        void AddNumericField(Control panel, string label, string propertyName, double value)
        {
            var group = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 5, 14, 0) };
            group.Controls.Add(new Label { AutoSize = true, Text = label, Margin = new Padding(0, 6, 5, 0) });
            var input = new TextBox
            {
                Text = value.ToString("0.###", CultureInfo.InvariantCulture),
                Width = 65,
                Margin = new Padding(0, 2, 4, 0)
            };
            input.Tag = propertyName;
            _numericInputs[propertyName] = input;
            group.Controls.Add(input);
            group.Controls.Add(new Label { AutoSize = true, Text = "mm", Margin = new Padding(0, 6, 0, 0) });
            panel.Controls.Add(group);
        }

        bool ApplyNumericInputs()
        {
            foreach (var pair in _numericInputs)
            {
                if (!double.TryParse(pair.Value.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || value <= 0)
                {
                    MessageBox.Show(this, $"Enter a positive decimal value for {pair.Key}.", "Invalid setting",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    pair.Value.Focus();
                    return false;
                }
                typeof(ModuleParams).GetProperty(pair.Key).SetValue(_prm, value, null);
            }
            _prm.CadFileHandlingAfterBuild = ((CadHandlingOption)_cadHandlingCombo.SelectedItem).Value;
            _prm.SaveScreenshotAfterBuild = _saveScreenshotCheckBox.Checked;
            try { _prm.ValidateForBuild(); }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Invalid settings", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            return true;
        }

        void LoadYaml()
        {
            if (_running) return;
            using (var dialog = new OpenFileDialog
            {
                Title = "Select configuration YAML",
                Filter = "YAML files (*.yaml;*.yml)|*.yaml;*.yml|All files (*.*)|*.*",
                InitialDirectory = File.Exists(_yamlPath) ? Path.GetDirectoryName(_yamlPath) : _exeDir,
                FileName = File.Exists(_yamlPath) ? Path.GetFileName(_yamlPath) : "default_config.yaml"
            })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    var loaded = ModuleParams.Load(dialog.FileName);
                    _prm = loaded;
                    _yamlPath = dialog.FileName;
                    RefreshConfigurationInputs();
                    SetStatus($"Loaded configuration: {_yamlPath}");
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, ex.Message, "Could not load YAML", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        void RefreshConfigurationInputs()
        {
            foreach (var pair in _numericInputs)
            {
                double value = (double)typeof(ModuleParams).GetProperty(pair.Key).GetValue(_prm, null);
                pair.Value.Text = value.ToString("0.###", CultureInfo.InvariantCulture);
            }
            for (int i = 0; i < _cadHandlingCombo.Items.Count; i++)
            {
                if (((CadHandlingOption)_cadHandlingCombo.Items[i]).Value == _prm.CadFileHandlingAfterBuild)
                {
                    _cadHandlingCombo.SelectedIndex = i;
                    break;
                }
            }
            _saveScreenshotCheckBox.Checked = _prm.SaveScreenshotAfterBuild;
        }

        void SaveConfigSnapshot()
        {
            if (_running || !ApplyNumericInputs()) return;
            try
            {
                string logName = Path.GetFileNameWithoutExtension(Log.FilePath);
                string timestamp = logName.Substring("disk_insert_run_log_".Length);
                _configSnapshotCount++;
                string fileName = $"disk_insert_run_log_{timestamp}_config{_configSnapshotCount}.yaml";
                string configDirectory = Path.Combine(_exeDir, "configs");
                Directory.CreateDirectory(configDirectory);
                string path = Path.Combine(configDirectory, fileName);
                _prm.SaveSnapshot(path, timestamp, DateTime.Now);
                SetStatus($"Configuration snapshot saved: {path}");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Could not save configuration snapshot",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        async Task RunSingleStage(int stageNumber)
        {
            if (_running || !ApplyNumericInputs()) return;
            await RunWithBusyState(async () =>
            {
                var stage = BuildStages.All.Single(s => s.Number == stageNumber);
                SetStatus($"Running stage {stageNumber}: {stage.Name}...");
                ModelDoc2 part = PreparePart(stageNumber);
                if (stageNumber > 0)
                {
                    var builder = new VariantBuilder(_sw.App, part);
                    await Task.Run(() => BuildStages.Run(builder, stageNumber, BuildStages.CreateGeometry(_prm), _prm));
                }
                MarkStepComplete(stageNumber);
                SetStatus($"Step {stageNumber} complete: {stage.Name}.");
            });
        }

        async Task RunAll()
        {
            if (_running || !ApplyNumericInputs()) return;
            await RunWithBusyState(async () =>
            {
                int buildNumber = _prm.NextBuildCount();
                _prm.SaveBuildCount(_yamlPath);
                ModelDoc2 part = null;
                try
                {
                    part = SelectedPartForRunAll();
                    var builder = new VariantBuilder(_sw.App, part);
                    foreach (var stage in BuildStages.GeometryStages)
                    {
                        SetStatus($"Running stage {stage.Number} of 13: {stage.Name}...");
                        await Task.Run(() => BuildStages.Run(builder, stage.Number, BuildStages.CreateGeometry(_prm), _prm));
                        MarkStepComplete(stage.Number);
                    }
                    SetStatus($"Build {buildNumber} complete. Applying output settings...");
                    await Task.Run(() => Program.FinishGeneratedPart(_sw.App, part, _prm, _exeDir));
                    if (_prm.CadFileHandlingAfterBuild == "save_close" || _prm.CadFileHandlingAfterBuild == "discard")
                        _part = null;
                    SetStatus($"Build {buildNumber} complete.");
                }
                finally
                {
                    if (part != null && (_prm.CadFileHandlingAfterBuild == "save_close" ||
                                         _prm.CadFileHandlingAfterBuild == "discard"))
                        _part = null;
                    UpdateDocumentLabel();
                }
            });
        }

        ModelDoc2 PreparePart(int stageNumber)
        {
            if (stageNumber == 0) return CreateNewPart();
            if (_part != null)
            {
                Activate(_part);
                return _part;
            }
            return GetActivePart();
        }

        ModelDoc2 GetActivePart()
        {
            var active = (ModelDoc2)_sw.App.ActiveDoc;
            if (active == null || active.GetType() != (int)swDocumentTypes_e.swDocPART)
                throw new InvalidOperationException("No active part. Run step 0 first or activate a part in SOLIDWORKS.");
            _part = active;
            UpdateDocumentLabel();
            return active;
        }

        List<ModelDoc2> OpenParts() => ((object[])_sw.App.GetDocuments() ?? new object[0])
            .Cast<ModelDoc2>()
            .Where(d => d != null && d.GetType() == (int)swDocumentTypes_e.swDocPART)
            .ToList();

        void RefreshPartList()
        {
            var previous = (_partSelectionCombo.SelectedItem as PartChoice)?.Part ?? _part;
            _partSelectionCombo.SelectedIndexChanged -= SelectPartFromMenu;
            _partSelectionCombo.Items.Clear();
            _partSelectionCombo.Items.Add(new PartChoice(null));
            foreach (var part in OpenParts()) _partSelectionCombo.Items.Add(new PartChoice(part));
            int selectedIndex = 0;
            if (previous != null)
            {
                for (int i = 1; i < _partSelectionCombo.Items.Count; i++)
                {
                    if (ReferenceEquals(((PartChoice)_partSelectionCombo.Items[i]).Part, previous))
                    {
                        selectedIndex = i;
                        break;
                    }
                }
            }
            _partSelectionCombo.SelectedIndex = selectedIndex;
            _partSelectionCombo.SelectedIndexChanged += SelectPartFromMenu;
        }

        void SelectPartFromMenu(object sender, EventArgs e)
        {
            var choice = _partSelectionCombo.SelectedItem as PartChoice;
            if (choice?.Part == null) return;
            _part = choice.Part;
            Activate(choice.Part);
            UpdateDocumentLabel();
        }

        ModelDoc2 SelectedPartForRunAll()
        {
            var choice = _partSelectionCombo.SelectedItem as PartChoice;
            if (choice == null || choice.Part == null) return CreateNewPart();
            _part = choice.Part;
            Activate(choice.Part);
            UpdateDocumentLabel();
            return choice.Part;
        }

        ModelDoc2 CreateNewPart()
        {
            var part = VariantBuilder.NewPart(_sw.App);
            _part = part;
            RefreshPartList();
            UpdateDocumentLabel();
            Log.Info($"GUI created part '{part.GetTitle()}'.");
            return part;
        }

        void Activate(ModelDoc2 part)
        {
            int error = 0;
            _sw.App.ActivateDoc3(part.GetTitle(), false,
                (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref error);
        }

        async Task RunWithBusyState(Func<Task> action)
        {
            _running = true;
            SetControlsEnabled(false);
            UseWaitCursor = true;
            try { await action(); }
            catch (Exception ex)
            {
                Log.Error(ex.Message);
                Log.Info(ex.ToString());
                SetStatus("Failed: " + ex.Message);
                MessageBox.Show(this, ex.Message, "Geometry build failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                UseWaitCursor = false;
                _running = false;
                SetControlsEnabled(true);
                UpdateDocumentLabel();
            }
        }

        void MarkStepComplete(int stageNumber)
        {
            if (InvokeRequired) { BeginInvoke(new Action<int>(MarkStepComplete), stageNumber); return; }
            _completionChecks[stageNumber].Visible = true;
        }

        void SetControlsEnabled(bool enabled)
        {
            _runAllButton.Enabled = enabled;
            _partSelectionCombo.Enabled = enabled;
            _cadHandlingCombo.Enabled = enabled;
            _saveScreenshotCheckBox.Enabled = enabled;
            foreach (var button in _stageButtons) button.Enabled = enabled;
            foreach (var input in _numericInputs.Values) input.ReadOnly = !enabled;
            foreach (var button in _configButtons) button.Enabled = enabled;
        }

        void SetStatus(string text)
        {
            if (InvokeRequired) { BeginInvoke(new Action<string>(SetStatus), text); return; }
            _statusLabel.Text = text;
            _statusLabel.Refresh();
            Log.Info("GUI: " + text);
        }

        void UpdateDocumentLabel()
        {
            if (InvokeRequired) { BeginInvoke(new Action(UpdateDocumentLabel)); return; }
            _documentLabel.Text = _part == null
                ? "No current part. Use step 0 to create one, or activate a part in SOLIDWORKS."
                : $"Current part: {_part.GetTitle()}";
        }
    }
}
