import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_bloc/flutter_bloc.dart';

import '../../core/di/locator.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/kintsugi_table.dart';
import '../../core/widgets/page_scaffold.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/windows_repair_media.dart';
import '../../domain/usecases/client_usecases.dart';
import '../settings/settings_state.dart';
import 'windows_repair_media_bloc.dart';

/// The Clients screen's Windows repair media: Microsoft's Windows 11 ISO per language, which the
/// Windows agent downloads for an in-place repair install when Windows Update is broken beyond DISM.
/// The server half is `IWindowsRepairMedia.cs`; the agent half is `repair_install.rs`.
class WindowsRepairMediaCard extends StatelessWidget {
  const WindowsRepairMediaCard({super.key});

  @override
  Widget build(BuildContext context) => BlocProvider(
        create: (_) => WindowsRepairMediaBloc(
          getMedia: locator<GetWindowsRepairMedia>(),
          requestMedia: locator<RequestWindowsRepairMedia>(),
        )..add(const WindowsRepairMediaRequested()),
        child: const _Card(),
      );
}

class _Card extends StatefulWidget {
  const _Card();

  @override
  State<_Card> createState() => _CardState();
}

class _CardState extends State<_Card> {
  final _downloadUrl = TextEditingController();
  final _sha256 = TextEditingController();
  final _build = TextEditingController();
  final _language = TextEditingController();

  @override
  void dispose() {
    for (final controller in [_downloadUrl, _sha256, _build, _language]) {
      controller.dispose();
    }
    super.dispose();
  }

  void _submit() => context.read<WindowsRepairMediaBloc>().add(WindowsRepairMediaMirrorRequested(
        downloadUrl: _downloadUrl.text.trim(),
        sha256: _sha256.text.trim(),
        // Not a number sends 0, which the server refuses with its own message under Build, so the
        // build rule lives in one place (WindowsRepairMediaRules).
        build: int.tryParse(_build.text.trim()) ?? 0,
        language: _language.text.trim(),
      ));

  @override
  Widget build(BuildContext context) =>
      BlocConsumer<WindowsRepairMediaBloc, SettingsState<WindowsRepairMediaStatus>>(
        // Cleared once the server has accepted the request, not when the button is pressed, so a
        // refused value stays in its field to correct.
        listenWhen: (previous, current) => !previous.saved && current.saved,
        listener: (_, _) {
          for (final controller in [_downloadUrl, _sha256, _build, _language]) {
            controller.clear();
          }
        },
        builder: (context, state) {
          final status = state.value;
          final job = status?.job;
          final running = status?.isRunning ?? false;

          return Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              const SizedBox(height: 32),
              const SectionHeader(
                title: 'Windows repair media',
                hints: [
                  HintText(
                    "When a PC's Windows Update is broken beyond what DISM can repair, the Windows agent "
                    'downloads the ISO for its language from here and runs an in-place repair install: '
                    'apps and files are kept, then the usual restart prompt. Add one ISO per language, '
                    'once per Windows feature release.',
                  ),
                ],
              ),
              if (status != null)
                status.media.isEmpty
                    ? const EmptyPanel(
                        'No repair media yet. PCs that need a repair install will wait until one is '
                        'added for their language.',
                      )
                    : _MediaTable(media: status.media)
              else if (state.loading)
                const LinearProgressIndicator(),
              const SizedBox(height: 24),
              if (job != null) _JobNotice(job: job),
              _form(state, running),
            ],
          );
        },
      );

  Widget _form(SettingsState<WindowsRepairMediaStatus> state, bool running) => SettingsFormPanel(
        maxWidth: 720,
        children: [
          const SubHeadingTight('Mirror an ISO'),
          const NumberedSteps([
            HintText('Open microsoft.com/software-download/windows11.'),
            HintText(
              'Under "Download Windows 11 Disk Image (ISO) for x64 devices", choose the edition, then '
              'the language your PCs were installed in.',
            ),
            HintText('Copy the 64-bit Download link. It works for 24 hours.'),
            HintText(
              'Copy the SHA-256 Microsoft lists for that language under "Verify your download".',
            ),
          ]),
          const HintText(
            'Build is the Windows build the ISO installs: 26100 is 24H2, 26200 is 25H2, 26300 is 26H2. '
            'Language is the tag Windows reports: en-GB for English International, en-US for English.',
          ),
          const HintText(
            'Pressing Mirror ISO approves it: Kintsugi signs this hash, build and language, downloads '
            'the ISO (about 7 GB, which can take tens of minutes) and offers it only if its SHA-256 '
            'matches. A new ISO for a language replaces the old one once it has downloaded and checked '
            'out.',
          ),
          LabelledField(
            label: 'Download link',
            child: KintsugiTextField(controller: _downloadUrl, errorText: state.errorFor('downloadUrl')),
          ),
          LabelledField(
            label: 'SHA-256',
            child: KintsugiTextField(controller: _sha256, errorText: state.errorFor('sha256')),
          ),
          LabelledField(
            label: 'Build',
            child: KintsugiTextField(
              controller: _build,
              hintText: '26300',
              keyboardType: TextInputType.number,
              errorText: state.errorFor('build'),
            ),
          ),
          LabelledField(
            label: 'Language',
            child: KintsugiTextField(
              controller: _language,
              hintText: 'en-GB',
              errorText: state.errorFor('language'),
            ),
          ),
          // A 409 (another download queued or running), or a failed read of the card.
          if (state.error != null) AlertBox.error(state.error!),
          Align(
            alignment: Alignment.centerLeft,
            child: PrimaryButton(
              label: 'Mirror ISO',
              busy: state.saving,
              onPressed: running || state.loading ? null : _submit,
            ),
          ),
        ],
      );
}

class _MediaTable extends StatelessWidget {
  const _MediaTable({required this.media});

  final List<WindowsRepairMedium> media;

  @override
  Widget build(BuildContext context) => KintsugiTable(
        minWidth: 720,
        columns: const [
          TableColumnSpec(label: 'Language', width: FlexColumnWidth(0.7)),
          TableColumnSpec(label: 'Build', width: FlexColumnWidth(0.6)),
          TableColumnSpec(label: 'Size', width: FlexColumnWidth(0.6)),
          TableColumnSpec(label: 'SHA-256', width: FlexColumnWidth(1.2)),
          TableColumnSpec(label: 'Mirrored', width: FlexColumnWidth(1.2)),
        ],
        rows: [
          for (final medium in media)
            KintsugiTableRow(
              cells: [
                Text(medium.language),
                Text('${medium.build}'),
                HintText('${(medium.sizeBytes / (1 << 30)).toStringAsFixed(1)} GB'),
                // Twelve characters is all a column has room for; the copy puts the whole hash on
                // the clipboard, since a selection can only take what is drawn.
                Row(
                  children: [
                    Tooltip(message: medium.sha256, child: CodeText(shorten(medium.sha256, 12), muted: true)),
                    IconActionButton(
                      icon: Icons.copy,
                      tooltip: 'Copy SHA-256',
                      onPressed: () => Clipboard.setData(ClipboardData(text: medium.sha256)),
                    ),
                  ],
                ),
                Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [LocalTimestamp(medium.mirroredUtc), HintText('by ${medium.requestedBy}')],
                ),
              ],
            ),
        ],
      );
}

class _JobNotice extends StatelessWidget {
  const _JobNotice({required this.job});

  final WindowsRepairMediaJob job;

  @override
  Widget build(BuildContext context) {
    final what = 'Windows build ${job.build} (${job.language}), asked for by ${job.requestedBy}';
    return switch (job.state) {
      WindowsRepairMediaJobState.queued =>
        AlertBox.info('Queued: $what.', child: const LinearProgressIndicator()),
      WindowsRepairMediaJobState.downloading => AlertBox.info(
          'Downloading $what. About 7 GB, so this can take tens of minutes.',
          child: const LinearProgressIndicator(),
        ),
      WindowsRepairMediaJobState.failed => AlertBox.error(
          // The reason last, since the server's ends with its own full stop.
          'Mirroring $what failed. A new request replaces it. ${job.error ?? 'No reason was recorded.'}',
        ),
    };
  }
}
