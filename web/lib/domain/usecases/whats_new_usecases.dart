import '../entities/whats_new.dart';
import '../repositories/repositories.dart';

/// Every What's new entry, newest first, for the What's new page and its popup.
class GetWhatsNew {
  const GetWhatsNew(this._repository);

  final WhatsNewRepository _repository;

  Future<List<WhatsNewUpdate>> call() => _repository.updates();
}
