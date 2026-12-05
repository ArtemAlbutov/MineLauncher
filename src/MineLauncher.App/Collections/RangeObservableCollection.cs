using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace MineLauncher.App.Collections;

/// <summary>
/// ObservableCollection с пачкой вместо уведомления на каждый элемент.
/// <para>
/// Игра пишет сотни строк в секунду. Раньше каждая строка была отдельным изменением коллекции на UI-потоке,
/// и лаунчер отбирал кадры у Minecraft. <see cref="AddRange"/> добавляет пачку и поднимает одно Reset-событие.
/// </para>
/// </summary>
public sealed class RangeObservableCollection<T> : ObservableCollection<T>
{
    /// <summary>Добавляет все элементы и уведомляет подписчиков один раз.</summary>
    public void AddRange(IReadOnlyList<T> items)
    {
        if (items.Count == 0)
            return;

        foreach (var item in items)
            Items.Add(item);

        NotifyReset();
    }

    /// <summary>
    /// Убирает первые <paramref name="count"/> элементов. При большой переполненной пачке список
    /// пересобирается целиком: удаление с начала по одному на 40 000 строк — это миллионы сдвигов.
    /// </summary>
    public void TrimStart(int count)
    {
        if (count <= 0)
            return;

        if (count >= Items.Count)
        {
            ClearFast();
            return;
        }

        if (count > 256)
        {
            var kept = Items.Skip(count).ToList();
            Items.Clear();
            foreach (var item in kept)
                Items.Add(item);
        }
        else
        {
            for (var i = 0; i < count; i++)
                Items.RemoveAt(0);
        }

        NotifyReset();
    }

    /// <summary>Очищает коллекцию одним событием.</summary>
    public void ClearFast()
    {
        if (Items.Count == 0)
            return;

        Items.Clear();
        NotifyReset();
    }

    private void NotifyReset()
    {
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
